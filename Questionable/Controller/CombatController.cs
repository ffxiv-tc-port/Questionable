using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using Microsoft.Extensions.Logging;
using Questionable.Controller.CombatModules;
using Questionable.Controller.Steps;
using Questionable.Controller.Utils;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Questing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using BattleNpcSubKind = Dalamud.Game.ClientState.Objects.Enums.BattleNpcSubKind;

namespace Questionable.Controller;

internal sealed class CombatController : IDisposable
{
    public enum EStatus
    {
        NotStarted,
        InCombat,
        Moving,
        Complete
    }

    private const float MaxTargetRange = 55f;
    private const float MaxNameplateRange = 50f;
    private readonly ChatFunctions _chatFunctions;
    private readonly IClientState _clientState;

    private readonly List<ICombatModule> _combatModules;
    private readonly ICondition _condition;
    private readonly ILogger<CombatController> _logger;
    private readonly MovementController _movementController;
    private readonly IObjectTable _objectTable;
    private readonly QuestFunctions _questFunctions;
    private readonly ITargetManager _targetManager;

    private CurrentFight? _currentFight;
    private ulong? _lastTargetId;
    private List<byte>? _previousQuestVariables;
    private bool _wasInCombat;
    private bool _unhandledFightNoticeShown;

    // 無參數 /lsync 是切換：送出後等狀態改變（或逾時）才准再送，每場 FATE 戰鬥最多送 MaxLevelSyncAttempts 次。
    private static readonly TimeSpan LevelSyncResponseTimeout = TimeSpan.FromSeconds(5);
    private const int MaxLevelSyncAttempts = 3;
    private int _levelSyncAttempts;
    private DateTime _levelSyncRetryAt = DateTime.MinValue;

    public CombatController(
        IEnumerable<ICombatModule> combatModules,
        MovementController movementController,
        ITargetManager targetManager,
        IObjectTable objectTable,
        ICondition condition,
        IClientState clientState,
        QuestFunctions questFunctions,
        ChatFunctions chatFunctions,
        ILogger<CombatController> logger)
    {
        _combatModules = [.. combatModules];
        logger.LogInformation("Combat modules registered (in order): {Modules}",
            string.Join(", ", _combatModules.Select(x => x.GetType().Name)));
        _movementController = movementController;
        _targetManager = targetManager;
        _objectTable = objectTable;
        _condition = condition;
        _clientState = clientState;
        _questFunctions = questFunctions;
        _chatFunctions = chatFunctions;
        _logger = logger;

        _clientState.TerritoryChanged += TerritoryChanged;
    }

    public bool IsRunning => _currentFight != null;

    /// <summary>
    /// 「沒有戰鬥模組接手」的提示這一輪自動任務還沒說過就回 <see langword="true"/> 並記下；
    /// <see cref="ResetUnhandledFightNotice"/> 由 QuestController 停止時呼叫。只在框架執行緒用。
    /// </summary>
    public bool TryClaimUnhandledFightNotice()
    {
        if (_unhandledFightNoticeShown)
        {
            return false;
        }

        _unhandledFightNoticeShown = true;
        return true;
    }

    public void ResetUnhandledFightNotice() => _unhandledFightNoticeShown = false;

    public void Dispose()
    {
        _clientState.TerritoryChanged -= TerritoryChanged;
        Stop("Dispose");
    }

    public bool Start(CombatData combatData)
    {
        Stop("Starting combat");

        ICombatModule? combatModule = null;
        if (combatData.CombatItemUse != null)
        {
            combatModule = _combatModules.OfType<ItemUseModule>().FirstOrDefault(x => x.CanHandleFight(combatData));
        }

        combatModule ??= _combatModules.FirstOrDefault(x => x.CanHandleFight(combatData));
        if (combatModule == null)
        {
            return false;
        }

        if (combatModule.Start(combatData))
        {
            _currentFight = new()
            {
                Module = combatModule,
                Data = combatData,
                LastDistanceCheck = DateTime.Now
            };
            _wasInCombat =
                combatData.SpawnType is EEnemySpawnType.QuestInterruption or EEnemySpawnType.FinishCombatIfAny;
            UpdateLastTargetAndQuestVariables(null);
            return true;
        }
        else
        {
            return false;
        }
    }

    public EStatus Update()
    {
        if (_currentFight == null)
        {
            return EStatus.Complete;
        }

        if (_movementController.IsPathfinding ||
            _movementController.IsPathRunning ||
            _movementController.MovementStartedAt > DateTime.Now.AddSeconds(-1))
        {
            return EStatus.Moving;
        }

        // Overworld enemies typically means that if we want to kill 3 enemies, we could have anywhere from 0 to 20
        // enemies in the area (0 if someone else killed them before, like can happen with bots in Fools' Falls in
        // La Noscea).
        //
        // For all 'normal' types, e.g. auto-spawning on entering an area, there's a fixed number of enemies that you're
        // fighting with, and the enemies in the overworld aren't relevant.
        if (_currentFight.Data.SpawnType is EEnemySpawnType.OverworldEnemies)
        {
            if (_targetManager.Target != null)
            {
                _lastTargetId = _targetManager.Target?.GameObjectId;
            }
            else
            {
                if (_lastTargetId != null)
                {
                    IGameObject? lastTarget = _objectTable.FirstOrDefault(x => x.GameObjectId == _lastTargetId);
                    if (lastTarget != null)
                    {
                        // wait until the game cleans up the target
                        if (lastTarget.IsDead)
                        {
                            ElementId? elementId = _currentFight.Data.ElementId;
                            QuestProgressInfo? questProgressInfo = elementId != null
                                ? _questFunctions.GetQuestProgressInfo(elementId)
                                : null;

                            if (questProgressInfo != null &&
                                questProgressInfo.Sequence == _currentFight.Data.Sequence &&
                                QuestWorkUtils.HasCompletionFlags(_currentFight.Data.CompletionQuestVariablesFlags) &&
                                QuestWorkUtils.MatchesQuestWork(_currentFight.Data.CompletionQuestVariablesFlags,
                                    questProgressInfo))
                            {
                                // would be the final enemy of the bunch
                                return EStatus.InCombat;
                            }
                            else if (questProgressInfo != null &&
                                     questProgressInfo.Sequence == _currentFight.Data.Sequence &&
                                     _previousQuestVariables != null &&
                                     !questProgressInfo.Variables.SequenceEqual(_previousQuestVariables))
                            {
                                UpdateLastTargetAndQuestVariables(null);
                            }
                            else
                            {
                                return EStatus.InCombat;
                            }
                        }
                    }
                    else
                    {
                        _lastTargetId = null;
                    }
                }
            }
        }

        IGameObject? target = _targetManager.Target;
        if (target != null)
        {
            int currentTargetPriority = GetKillPriority(target).Priority;
            IGameObject? nextTarget = FindNextTarget();
            int nextTargetPriority = nextTarget != null ? GetKillPriority(nextTarget).Priority : 0;

            if (nextTarget != null && nextTarget.Equals(target))
            {
                if (!IsMovingOrShouldMove(target))
                {
                    try
                    {
                        _currentFight.Module.Update(target);
                    }
                    catch(TaskException e)
                    {
                        _logger.LogWarning(e, "Combat was interrupted, stopping: {Exception}", e.Message);
                        SetTarget(null);
                    }
                }
            }
            else if (nextTarget != null)
            {
                if (nextTargetPriority > currentTargetPriority || currentTargetPriority == 0)
                {
                    SetTarget(nextTarget);
                }
            }
            else
            {
                SetTarget(null);
            }
        }
        else
        {
            IGameObject? nextTarget = FindNextTarget();
            if (nextTarget is { IsDead: false })
            {
                SetTarget(nextTarget);
            }
        }

        UpdateFateLevelSync(_targetManager.Target);

        if (_condition[ConditionFlag.InCombat])
        {
            _wasInCombat = true;
            return EStatus.InCombat;
        }
        else if (_wasInCombat)
        {
            return EStatus.Complete;
        }
        else
        {
            return EStatus.InCombat;
        }
    }

    /// <summary>打 FATE 的討伐目標時還沒等級同步就送一次 /lsync，等同步狀態改變才准再送。只從 <see cref="Update"/> 呼叫。</summary>
    private unsafe void UpdateFateLevelSync(IGameObject? target)
    {
        if (_currentFight == null || _currentFight.Data.SpawnType != EEnemySpawnType.FateEnemies)
        {
            return;
        }

        if (PlayerState.Instance()->IsLevelSynced)
        {
            if (_levelSyncAttempts > 0)
            {
                _logger.LogInformation("Level sync is active after {Attempts} /lsync command(s)", _levelSyncAttempts);
                _levelSyncAttempts = 0;
                _levelSyncRetryAt = DateTime.MinValue;
            }

            return;
        }

        if (target is not IBattleNpc { IsDead: false } ||
            _currentFight.Data.ComplexCombatDatas.Count > 0 ||
            !_currentFight.Data.KillEnemyDataIds.Contains(GameFunctions.GetBaseID(target)))
        {
            return;
        }

        DateTime now = DateTime.Now;
        // 送不出聊天指令時跳過：每幀都會走到這裡，擲例外會變成每幀一次。
        if (now < _levelSyncRetryAt || !_chatFunctions.IsAvailable)
        {
            return;
        }

        if (_levelSyncAttempts >= MaxLevelSyncAttempts)
        {
            _logger.LogInformation("Still not level synced after {Attempts} /lsync command(s), not sending more during this fight",
                _levelSyncAttempts);
            _levelSyncRetryAt = DateTime.MaxValue;
            return;
        }

        _levelSyncAttempts++;
        _levelSyncRetryAt = now + LevelSyncResponseTimeout;
        _logger.LogInformation("Not level synced while fighting FATE target {DataId}, sending /lsync (attempt {Attempt}/{Max})",
            GameFunctions.GetBaseID(target), _levelSyncAttempts, MaxLevelSyncAttempts);
        _chatFunctions.ExecuteCommand("/lsync");
    }

    private IGameObject? FindNextTarget()
    {
        if (_currentFight == null)
        {
            return null;
        }

        // check if any complex combat conditions are fulfilled
        List<ComplexCombatData> complexCombatData = _currentFight.Data.ComplexCombatDatas;
        if (complexCombatData.Count > 0)
        {
            for(int i = 0; i < complexCombatData.Count; ++i)
            {
                if (_currentFight.Data.CompletedComplexDatas.Contains(i))
                {
                    continue;
                }

                ComplexCombatData condition = complexCombatData[i];
                if (condition.RewardItemId != null && condition.RewardItemCount != null)
                {
                    unsafe
                    {
                        InventoryManager* inventoryManager = InventoryManager.Instance();
                        if (inventoryManager->GetInventoryItemCount(condition.RewardItemId.Value) >=
                            condition.RewardItemCount.Value)
                        {
                            _logger.LogInformation(
                                "Complex combat condition fulfilled: itemCount({ItemId}) >= {ItemCount}",
                                condition.RewardItemId, condition.RewardItemCount);
                            _currentFight.Data.CompletedComplexDatas.Add(i);
                            continue;
                        }
                    }
                }

                if (QuestWorkUtils.HasCompletionFlags(condition.CompletionQuestVariablesFlags) &&
                    _currentFight.Data.ElementId is QuestId questId)
                {
                    QuestProgressInfo? questWork = _questFunctions.GetQuestProgressInfo(questId);
                    if (questWork != null &&
                        QuestWorkUtils.MatchesQuestWork(condition.CompletionQuestVariablesFlags, questWork))
                    {
                        _logger.LogInformation("Complex combat condition fulfilled: QuestWork matches");
                        _currentFight.Data.CompletedComplexDatas.Add(i);
                    }
                }
            }
        }

        IGameObject? player = _objectTable[0];
        if (player == null)
        {
            return null;
        }

        // 戰鬥中每幀跑：手寫一趟取代 LINQ 排序。同優先度取較近、再平手取先列舉到的（與穩定排序同結果）。
        Vector3 playerPosition = player.Position;
        IGameObject? best = null;
        int bestPriority = 0;
        float bestDistance = float.MaxValue;
        foreach (IGameObject gameObject in _objectTable)
        {
            int priority = GetKillPriorityValue(gameObject);
            if (priority <= 0)
            {
                continue;
            }

            float distance = Vector3.Distance(gameObject.Position, playerPosition);
            if (priority > bestPriority || (priority == bestPriority && distance < bestDistance))
            {
                best = gameObject;
                bestPriority = priority;
                bestDistance = distance;
            }
        }

        return best;
    }

    public (int Priority, string Reason) GetKillPriority(IGameObject gameObject)
    {
        (int? rawPriority, string reason) = GetRawKillPriority(gameObject);
        if (rawPriority == null)
        {
            return (0, reason);
        }

        return GetEnmityBonus(gameObject) switch
        {
            EnmityBonus.Targeted => (rawPriority.Value + 150, reason + "/Targeted"),
            EnmityBonus.Enmity => (rawPriority.Value + 125, reason + "/Enmity"),
            _ => (rawPriority.Value, reason),
        };
    }

    /// <summary>與 <see cref="GetKillPriority"/> 同值，但不組原因字串（每幀找目標用）。</summary>
    private int GetKillPriorityValue(IGameObject gameObject)
    {
        int? rawPriority = GetRawKillPriority(gameObject).Priority;
        if (rawPriority == null)
        {
            return 0;
        }

        return GetEnmityBonus(gameObject) switch
        {
            EnmityBonus.Targeted => rawPriority.Value + 150,
            EnmityBonus.Enmity => rawPriority.Value + 125,
            _ => rawPriority.Value,
        };
    }

    private enum EnmityBonus
    {
        None,
        Targeted,
        Enmity,
    }

    // priority is a value between 0 and 100 inclusive; we want to always kill enemies we have fight with on first
    private unsafe EnmityBonus GetEnmityBonus(IGameObject gameObject)
    {
        if (gameObject is not IBattleNpc battleNpc || !battleNpc.StatusFlags.HasFlag(StatusFlags.InCombat))
        {
            return EnmityBonus.None;
        }

        // stuff trying to kill us
        if (gameObject.TargetObjectId == _objectTable[0]?.GameObjectId)
        {
            return EnmityBonus.Targeted;
        }

        // stuff on our enmity list that's not necessarily targeting us；用 ref 讀，不整份複製仇恨表。
        ref Hater haters = ref UIState.Instance()->Hater;
        // HaterCount 是遊戲寫入的 int，Haters 是 FixedSizeArray32 —— 兩者無結構保證，夾到容量內。
        int haterCount = Math.Min(haters.HaterCount, haters.Haters.Length);
        for(int i = 0; i < haterCount; ++i)
        {
            if (haters.Haters[i].EntityId == gameObject.GameObjectId)
            {
                return EnmityBonus.Enmity;
            }
        }

        return EnmityBonus.None;
    }

    private unsafe (int? Priority, string Reason) GetRawKillPriority(IGameObject gameObject)
    {
        if (_currentFight == null)
        {
            return (null, "Not Fighting");
        }

        if (gameObject is IBattleNpc battleNpc)
        {
            if (!_currentFight.Module.CanAttack(battleNpc))
            {
                return (null, "Can't attack");
            }

            if (battleNpc.IsDead)
            {
                return (null, "Dead");
            }

            if (!battleNpc.IsTargetable)
            {
                return (null, "Untargetable");
            }

            List<ComplexCombatData> complexCombatData = _currentFight.Data.ComplexCombatDatas;
            GameObject* gameObjectStruct = (GameObject*)gameObject.Address;
            if (gameObjectStruct->FateId != 0 &&
                gameObject.TargetObjectId != _objectTable[0]?.GameObjectId &&
                _currentFight.Data.SpawnType != EEnemySpawnType.FateEnemies)
            {
                return (null, "FATE mob");
            }

            Vector3 ownPosition = _objectTable[0]?.Position ?? Vector3.Zero;
            bool expectQuestMarker;
            if (_currentFight.Data.SpawnType == EEnemySpawnType.FinishCombatIfAny)
            {
                expectQuestMarker = false;
            }
            else if (_currentFight.Data.SpawnType == EEnemySpawnType.OverworldEnemies &&
                     Vector3.Distance(ownPosition, battleNpc.Position) >= MaxNameplateRange)
            {
                expectQuestMarker = false;
            }
            else
            {
                expectQuestMarker = true;
            }

            if (complexCombatData.Count > 0)
            {
                for(int i = 0; i < complexCombatData.Count; ++i)
                {
                    if (_currentFight.Data.CompletedComplexDatas.Contains(i))
                    {
                        continue;
                    }

                    if (expectQuestMarker &&
                        !complexCombatData[i].IgnoreQuestMarker &&
                        gameObjectStruct->NamePlateIconId == 0)
                    {
                        continue;
                    }

                    if (complexCombatData[i].DataId == GameFunctions.GetBaseID(battleNpc) &&
                        (complexCombatData[i].NameId == null || complexCombatData[i].NameId == battleNpc.NameId))
                    {
                        return (100, "CCD");
                    }
                }
            }
            else
            {
                if ((!expectQuestMarker || gameObjectStruct->NamePlateIconId != 0 || _currentFight.Data.SpawnType == EEnemySpawnType.FateEnemies) &&
                    _currentFight.Data.KillEnemyDataIds.Contains(GameFunctions.GetBaseID(battleNpc)))
                {
                    return (90, "KED");
                }
            }

            // enemies that we have aggro on
            if (battleNpc.BattleNpcKind is BattleNpcSubKind.BattleNpcPart or BattleNpcSubKind.Enemy)
            {
                // npc that starts a fate or does turn-ins; not sure why they're marked as hostile
                if (gameObjectStruct->NamePlateIconId is 60093 or 60732)
                {
                    return (null, "FATE NPC");
                }

                return (0, "Not part of quest");
            }

            return (null, "Wrong BattleNpcKind");
        }
        else
        {
            return (null, "Not BattleNpc");
        }
    }

    private void SetTarget(IGameObject? target)
    {
        if (target == null)
        {
            if (_targetManager.Target != null)
            {
                _logger.LogInformation("Clearing target");
                _targetManager.Target = null;
            }
        }
        else if (Vector3.Distance(_objectTable[0]!.Position, target.Position) > MaxTargetRange)
        {
            _logger.LogInformation("Moving to target, distance: {Distance:N2}",
                Vector3.Distance(_objectTable[0]!.Position, target.Position));
            MoveToTarget(target);
        }
        else
        {
            _logger.LogInformation("Setting target to {TargetName} ({TargetId:X8})", target.Name.ToString(),
                target.GameObjectId);
            _targetManager.Target = target;
            MoveToTarget(target);
        }
    }

    private bool IsMovingOrShouldMove(IGameObject gameObject)
    {
        if (_movementController.IsPathfinding || _movementController.IsPathRunning)
        {
            return true;
        }

        if (DateTime.Now > _currentFight!.LastDistanceCheck.AddSeconds(10))
        {
            MoveToTarget(gameObject);
            _currentFight!.LastDistanceCheck = DateTime.Now;
            return true;
        }

        return false;
    }

    private void MoveToTarget(IGameObject gameObject)
    {
        IGameObject? player = _objectTable[0];
        if (player == null)
        {
            return; // uh oh
        }

        float hitboxOffset = player.HitboxRadius + gameObject.HitboxRadius;
        float actualDistance = Vector3.Distance(player.Position, gameObject.Position);
        float maxDistance = ((IPlayerCharacter)player).ClassJob.ValueNullable?.Role is 3 or 4 ? 20f : 2.9f;
        bool outOfRange = actualDistance - hitboxOffset >= maxDistance;
        bool isInLineOfSight = IsInLineOfSight(gameObject);
        if (outOfRange || !isInLineOfSight)
        {
            bool useNavmesh = actualDistance - hitboxOffset > 5f;
            if (!outOfRange && !isInLineOfSight)
            {
                maxDistance = Math.Min(maxDistance, actualDistance) / 2;
                useNavmesh = true;
            }

            if (!useNavmesh)
            {
                _logger.LogInformation("Moving to {TargetName} ({DataId}) to attack", gameObject.Name,
                    GameFunctions.GetBaseID(gameObject));
                _movementController.NavigateTo(EMovementType.Combat, null, [gameObject.Position], false, false,
                    maxDistance + hitboxOffset - 0.25f, float.MaxValue);
            }
            else
            {
                _logger.LogInformation("Moving to {TargetName} ({DataId}) to attack (with navmesh)", gameObject.Name,
                    GameFunctions.GetBaseID(gameObject));
                _movementController.NavigateTo(EMovementType.Combat, null, gameObject.Position, false, false,
                    maxDistance + hitboxOffset - 0.25f, float.MaxValue);
            }
        }
    }

    internal unsafe bool IsInLineOfSight(IGameObject target)
    {
        Vector3 sourcePos = _objectTable[0]!.Position;
        sourcePos.Y += 2;

        Vector3 targetPos = target.Position;
        targetPos.Y += 2;

        Vector3 direction = targetPos - sourcePos;
        float distance = direction.Length();

        direction = Vector3.Normalize(direction);

        Vector3 originVect = new(sourcePos.X, sourcePos.Y, sourcePos.Z);
        Vector3 directionVect = new(direction.X, direction.Y, direction.Z);

        RaycastHit hit;
        int* flags = stackalloc int[] { 0x4000, 0, 0x4000, 0 };

        // 🔴 Framework.Instance() 回的是全域指標槽的內容，遊戲還沒建好／正在拆掉 Framework 時合法為 null；
        //    BGCollisionModule 也只是普通指標欄位。裸鏈解參考是 try/catch 攔不到的 AccessViolation。
        // fail-closed：拿不到碰撞模組就回 false＝「視線被擋」，呼叫端對 false 的反應是往目標靠近（良性）；
        //    回 true 等於在零依據下宣稱「看得到」。熱路徑，刻意不寫 log。
        Framework* framework = Framework.Instance();
        BGCollisionModule* collision = framework != null ? framework->BGCollisionModule : null;
        if (collision == null)
            return false;

        bool isLoSBlocked =
            collision->RaycastMaterialFilter(&hit, &originVect, &directionVect, distance,
                1, flags);

        return !isLoSBlocked;
    }

    private void UpdateLastTargetAndQuestVariables(IGameObject? target)
    {
        _lastTargetId = target?.GameObjectId;
        _previousQuestVariables = _currentFight!.Data.ElementId != null
            ? _questFunctions.GetQuestProgressInfo(_currentFight.Data.ElementId)?.Variables
            : null;
        /*
        _logger.LogTrace("UpdateTargetData: {TargetId}; {QuestVariables}",
            target?.GameObjectId.ToString("X8", CultureInfo.InvariantCulture) ?? "null",
            _previousQuestVariables != null ? string.Join(", ", _previousQuestVariables) : "null");
        */
    }

    /// <summary>停止目前的戰鬥。</summary>
    /// <param name="defer">
    /// 不是 <see langword="null"/> 時，<b>只有那一行記錄</b>交給它安排；
    /// 停戰鬥的動作與狀態重設仍然當場同步做。
    /// </param>
    /// <remarks>
    /// 🔴 <c>QuestController</c> 是持著 <c>_progressLock</c> 呼叫這一支的
    /// （<c>ClearTasksInternal</c>／<c>ExecuteNextStep</c>／<c>StopAllDueToConditionFailed</c>），
    /// 而 <c>ILogger</c> 最後落到 Dalamud 的 Serilog sink——那邊自己有鎖、還會做檔案 I/O。
    /// 📌 延後的那一段把 <c>BeginScope(label)</c> 一起帶進去重建，前綴才不會掉；
    /// <paramref name="defer"/> 不給的時候就地執行。
    /// </remarks>
    public void Stop(string label, Action<Action>? defer = null)
    {
        using IDisposable? scope = _logger.BeginScope(label);
        if (_currentFight != null)
        {
            if (defer != null)
            {
                defer(() =>
                {
                    using IDisposable? deferredScope = _logger.BeginScope(label);
                    _logger.LogInformation("Stopping current fight");
                });
            }
            else
            {
                _logger.LogInformation("Stopping current fight");
            }

            // 戰鬥模組會打外部插件（BMR／RSR）；擲了也要把下面的狀態重設做完。
            try
            {
                _currentFight.Module.Stop();
            }
            catch (Exception e)
            {
                if (defer != null)
                {
                    defer(() =>
                    {
                        using IDisposable? deferredScope = _logger.BeginScope(label);
                        _logger.LogInformation(e, "Stopping the combat module failed");
                    });
                }
                else
                {
                    _logger.LogInformation(e, "Stopping the combat module failed");
                }
            }
        }

        _currentFight = null;
        _wasInCombat = false;
        _levelSyncAttempts = 0;
        _levelSyncRetryAt = DateTime.MinValue;
    }

    private void TerritoryChanged(ushort territoryId)
    {
        Stop("TerritoryChanged");
    }

    private sealed class CurrentFight
    {
        public required ICombatModule Module { get; init; }
        public required CombatData Data { get; init; }
        public required DateTime LastDistanceCheck { get; set; }
    }

    public sealed class CombatData
    {
        public required ElementId? ElementId { get; init; }
        public required int Sequence { get; init; }
        public required IList<QuestWorkValue?> CompletionQuestVariablesFlags { get; init; }
        public required EEnemySpawnType SpawnType { get; init; }
        public required List<uint> KillEnemyDataIds { get; init; }
        public required List<ComplexCombatData> ComplexCombatDatas { get; init; }
        public required CombatItemUse? CombatItemUse { get; init; }

        public HashSet<int> CompletedComplexDatas { get; } = [];
    }
}
