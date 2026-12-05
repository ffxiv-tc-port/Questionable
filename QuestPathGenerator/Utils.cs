using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Json.Schema;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Questionable.QuestPathGenerator;

public static class Utils
{
    public static List<AdditionalText> RegisterSchemas(GeneratorExecutionContext context)
    {
        var commonAethernetShardFile =
            context.AdditionalFiles.Single(x => Path.GetFileName(x.Path) == "common-aethernetshard.json");
        var commonAetheryteFile =
            context.AdditionalFiles.Single(x => Path.GetFileName(x.Path) == "common-aetheryte.json");
        var commonClassJobFile =
            context.AdditionalFiles.Single(x => Path.GetFileName(x.Path) == "common-classjob.json");
        var commonCompletionFlagsFile =
            context.AdditionalFiles.Single(x => Path.GetFileName(x.Path) == "common-completionflags.json");
        var commonVector3File = context.AdditionalFiles.Single(x => Path.GetFileName(x.Path) == "common-vector3.json");
        var gatheringSchemaFile =
            context.AdditionalFiles.SingleOrDefault(x => Path.GetFileName(x.Path) == "gatheringlocation-v1.json");
        var questSchemaFile = context.AdditionalFiles.SingleOrDefault(x => Path.GetFileName(x.Path) == "quest-v1.json");

        SchemaRegistry.Global.Register(
            new Uri(
                "https://qstxiv.github.io/schema/common-aethernetshard.json"),
            JsonSchema.FromText(commonAethernetShardFile.GetText()!.ToString()));
        SchemaRegistry.Global.Register(
            new Uri(
                "https://qstxiv.github.io/schema/common-aetheryte.json"),
            JsonSchema.FromText(commonAetheryteFile.GetText()!.ToString()));
        SchemaRegistry.Global.Register(
            new Uri(
                "https://qstxiv.github.io/schema/common-classjob.json"),
            JsonSchema.FromText(commonClassJobFile.GetText()!.ToString()));
        SchemaRegistry.Global.Register(
            new Uri(
                "https://qstxiv.github.io/schema/common-completionflags.json"),
            JsonSchema.FromText(commonCompletionFlagsFile.GetText()!.ToString()));
        SchemaRegistry.Global.Register(
            new Uri("https://qstxiv.github.io/schema/common-vector3.json"),
            JsonSchema.FromText(commonVector3File.GetText()!.ToString()));

        if (gatheringSchemaFile != null)
        {
            SchemaRegistry.Global.Register(
                new Uri(
                    "https://qstxiv.github.io/schema/gatheringlocation-v1.json"),
                JsonSchema.FromText(gatheringSchemaFile.GetText()!.ToString()));
        }

        if (questSchemaFile != null)
        {
            SchemaRegistry.Global.Register(
                new Uri("https://qstxiv.github.io/schema/quest-v1.json"),
                JsonSchema.FromText(questSchemaFile.GetText()!.ToString()));
        }

        List<AdditionalText?> jsonSchemaFiles =
        [
            commonAethernetShardFile,
            commonAetheryteFile,
            commonClassJobFile,
            commonCompletionFlagsFile,
            commonVector3File,
            gatheringSchemaFile,
            questSchemaFile
        ];
        return jsonSchemaFiles.Where(x => x != null).Cast<AdditionalText>().ToList();
    }

    private static readonly Uri[] KnownDataSchemas =
    [
        new("https://qstxiv.github.io/schema/quest-v1.json"),
        new("https://qstxiv.github.io/schema/gatheringlocation-v1.json"),
    ];

    /// <param name="unrecognizedSchema">
    /// 非 null 時，<c>$schema</c> 缺少或不是任何產生器認得的格式（例：quest-v2）的檔各報一則。
    /// 另一個產生器的格式不報：兩個產生器會看到同一批 AdditionalFiles。
    /// </param>
    /// <param name="duplicateId">非 null 時，編號跟前面某個檔重複的檔各報一則（照舊兩個都產生，載入時後者蓋前者）。</param>
    /// <param name="missingId">非 null 時，檔名沒有「編號_」前綴、而 <c>$schema</c> 是這個產生器格式的檔各報一則（照舊略過）。</param>
    public static IEnumerable<(T, JsonNode)> GetAdditionalFiles<T>(GeneratorExecutionContext context,
        List<AdditionalText> jsonSchemaFiles, JsonSchema jsonSchema, DiagnosticDescriptor invalidJson,
        Func<string, T> idParser, DiagnosticDescriptor? unrecognizedSchema = null,
        DiagnosticDescriptor? duplicateId = null, DiagnosticDescriptor? missingId = null)
    {
        Dictionary<T, string> seenIds = new();
        foreach (var additionalFile in context.AdditionalFiles)
        {
            if (additionalFile == null || jsonSchemaFiles.Contains(additionalFile))
                continue;

            if (Path.GetExtension(additionalFile.Path) != ".json")
                continue;

            string name = Path.GetFileName(additionalFile.Path);
            if (!name.Contains("_"))
            {
                if (missingId != null && HasSchema(additionalFile, jsonSchema))
                    context.ReportDiagnostic(Diagnostic.Create(missingId, null, name));
                continue;
            }

            T id = idParser(name.Substring(0, name.IndexOf('_')));

            var text = additionalFile.GetText();
            if (text == null)
                continue;

            var node = JsonNode.Parse(text.ToString());
            if (node == null)
                continue;

            string? schemaLocation = node["$schema"]?.GetValue<string?>();
            Uri? schemaUri = null;
            if (schemaLocation == null || !Uri.TryCreate(schemaLocation, UriKind.Absolute, out schemaUri) ||
                schemaUri != jsonSchema.GetId())
            {
                if (unrecognizedSchema != null && (schemaUri == null || !KnownDataSchemas.Contains(schemaUri)))
                {
                    context.ReportDiagnostic(Diagnostic.Create(unrecognizedSchema, null, name,
                        schemaLocation ?? "(none)"));
                }

                continue;
            }

            var evaluationResult = jsonSchema.Evaluate(node, new EvaluationOptions
            {
                Culture = CultureInfo.InvariantCulture,
                OutputFormat = OutputFormat.List,
            });
            // HasErrors 只看根節點；List 輸出的巢狀錯誤在 Details，要用 IsValid 才看得到
            if (!evaluationResult.IsValid)
            {
                var error = Diagnostic.Create(invalidJson,
                    null,
                    Path.GetFileName(additionalFile.Path));
                context.ReportDiagnostic(error);
                continue;
            }

            if (seenIds.TryGetValue(id, out string? firstName))
            {
                if (duplicateId != null)
                    context.ReportDiagnostic(Diagnostic.Create(duplicateId, null, name, firstName));
            }
            else
            {
                seenIds.Add(id, name);
            }

            yield return (id, node);
        }
    }

    private static bool HasSchema(AdditionalText file, JsonSchema jsonSchema)
    {
        try
        {
            string? text = file.GetText()?.ToString();
            JsonNode? node = text == null ? null : JsonNode.Parse(text);
            string? schemaLocation = node?["$schema"]?.GetValue<string?>();
            return schemaLocation != null && Uri.TryCreate(schemaLocation, UriKind.Absolute, out Uri? uri) &&
                   uri == jsonSchema.GetId();
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static List<MethodDeclarationSyntax> CreateMethods<TId, TQuest>(string prefix,
        List<IGrouping<string, (TId, TQuest)>> partitions,
        Func<List<(TId, TQuest)>, StatementSyntax[]> toInitializers)
    {
        List<MethodDeclarationSyntax> methods =
        [
            MethodDeclaration(
                    PredefinedType(
                        Token(SyntaxKind.VoidKeyword)),
                    Identifier(prefix))
                .WithModifiers(
                    TokenList(
                        Token(SyntaxKind.PrivateKeyword),
                        Token(SyntaxKind.StaticKeyword)))
                .WithBody(
                    Block(
                        partitions
                            .Select(x =>
                                ExpressionStatement(
                                    InvocationExpression(
                                        IdentifierName(x.Key))))))
        ];

        foreach (var partition in partitions)
        {
            methods.Add(MethodDeclaration(
                    PredefinedType(
                        Token(SyntaxKind.VoidKeyword)),
                    Identifier(partition.Key))
                .WithModifiers(
                    TokenList(
                        Token(SyntaxKind.PrivateKeyword),
                        Token(SyntaxKind.StaticKeyword)))
                .WithBody(
                    Block(toInitializers(partition.ToList()))));
        }

        return methods;
    }
}
