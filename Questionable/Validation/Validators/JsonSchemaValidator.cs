using Json.Schema;
using Questionable.Model;
using Questionable.Model.Questing;
using Questionable.QuestPaths;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
namespace Questionable.Validation.Validators;

internal sealed class JsonSchemaValidator : IQuestValidator
{
    /// <remarks>
    /// Reset／Enqueue 在重新載入的呼叫端執行緒上、Validate 在背景驗證工作上，兩邊不共用 QuestValidator 的
    /// 執行閘門（那把只給背景工作取）⇒ 字典本身另用一把只包單次存取的鎖。
    /// </remarks>
    private readonly Dictionary<ElementId, JsonNode> _questNodes = [];
    private JsonSchema? _questSchema;

    public JsonSchemaValidator()
    {
        SchemaRegistry.Global.Register(
            new("https://qstxiv.github.io/schema/common-aethernetshard.json"),
            JsonSchema.FromStream(AssemblyModelLoader.CommonAethernetShard).AsTask().Result);
        SchemaRegistry.Global.Register(
            new("https://qstxiv.github.io/schema/common-aetheryte.json"),
            JsonSchema.FromStream(AssemblyModelLoader.CommonAetheryte).AsTask().Result);
        SchemaRegistry.Global.Register(
            new("https://qstxiv.github.io/schema/common-classjob.json"),
            JsonSchema.FromStream(AssemblyModelLoader.CommonClassJob).AsTask().Result);
        SchemaRegistry.Global.Register(
            new("https://qstxiv.github.io/schema/common-completionflags.json"),
            JsonSchema.FromStream(AssemblyModelLoader.CommonCompletionFlags).AsTask().Result);
        SchemaRegistry.Global.Register(
            new("https://qstxiv.github.io/schema/common-vector3.json"),
            JsonSchema.FromStream(AssemblyModelLoader.CommonVector3).AsTask().Result);
    }

    public IEnumerable<ValidationIssue> Validate(Quest quest)
    {
        _questSchema ??= JsonSchema.FromStream(AssemblyQuestLoader.QuestSchema).AsTask().Result;

        JsonNode? questNode;
        bool found;
        lock (_questNodes)
        {
            found = _questNodes.TryGetValue(quest.Id, out questNode);
        }

        if (found && questNode != null)
        {
            EvaluationResults evaluationResult = _questSchema.Evaluate(questNode, new()
            {
                Culture = CultureInfo.InvariantCulture,
                OutputFormat = OutputFormat.List
            });
            if (!evaluationResult.IsValid)
            {
                yield return new()
                {
                    ElementId = quest.Id,
                    Sequence = null,
                    Step = null,
                    Type = EIssueType.InvalidJsonSchema,
                    Severity = EIssueSeverity.Error,
                    Description = "JSON Validation failed"
                };
            }
        }
    }

    public void Reset()
    {
        lock (_questNodes)
        {
            _questNodes.Clear();
        }
    }

    public void Enqueue(ElementId elementId, JsonNode questNode)
    {
        lock (_questNodes)
        {
            _questNodes[elementId] = questNode;
        }
    }
}
