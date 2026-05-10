using Automaton.Core.Abstracts;
using Automaton.Core.Interfaces;
using Automaton.Tools.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Automaton.Tools.Tools;

public sealed class CSharpAstEditTool : BaseTool<CSharpAstEditToolParameters>
{
    public override string Id => "csharp_ast_edit";

    public override string Description =>
        "Performs C# syntax-aware declaration replacement by symbol name. Prefer this for editing classes, methods, properties, fields, enums, records, and interfaces in C# files.";

    public override JsonSchema Parameters { get; }

    public CSharpAstEditTool()
    {
        Parameters = CreateSchema(
            new Dictionary<string, JsonSchemaProperty>
            {
                ["filePath"] = Property("string", "The absolute path to the C# file to modify."),
                ["symbolKind"] = Property("string", "The declaration kind to replace.", new List<string> { "class", "record", "struct", "interface", "enum", "method", "property", "field" }),
                ["symbolName"] = Property("string", "The declaration name to replace."),
                ["newDeclaration"] = Property("string", "The full replacement declaration text."),
                ["containingType"] = Property("string", "Optional containing type name for nested members like methods or properties.")
            },
            new List<string> { "filePath", "symbolKind", "symbolName", "newDeclaration" });
    }

    protected override async Task<ToolResult> ExecuteInternalAsync(CSharpAstEditToolParameters parameters, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(parameters.FilePath))
        {
            throw new ArgumentException("filePath is required");
        }

        if (!parameters.FilePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("csharp_ast_edit only supports .cs files.");
        }

        var filePath = await FileEditSupport.ResolvePathAndCheckPermissionAsync(context, parameters.FilePath);
        var originalContent = await FileEditSupport.ReadFileAsync(filePath, context.CancellationToken);
        var syntaxTree = CSharpSyntaxTree.ParseText(originalContent, cancellationToken: context.CancellationToken);
        var root = await syntaxTree.GetRootAsync(context.CancellationToken);

        var oldNode = FindTargetNode(root, parameters);
        if (oldNode == null)
        {
            throw new ArgumentException($"Could not find {parameters.SymbolKind} '{parameters.SymbolName}' in the target file.");
        }

        var newNode = ParseReplacementNode(parameters.SymbolKind, parameters.NewDeclaration);
        var newRoot = root.ReplaceNode(oldNode, newNode.WithTriviaFrom(oldNode));
        var newContent = newRoot.ToFullString();

        await FileEditSupport.WriteFileAsync(filePath, newContent, context.CancellationToken);

        return FileEditSupport.CreateEditResult(
            filePath,
            Path.GetFileName(filePath),
            originalContent,
            newContent,
            new Dictionary<string, object>
            {
                ["symbolKind"] = parameters.SymbolKind,
                ["symbolName"] = parameters.SymbolName,
                ["containingType"] = parameters.ContainingType ?? string.Empty
            });
    }

    private static SyntaxNode? FindTargetNode(SyntaxNode root, CSharpAstEditToolParameters parameters)
    {
        var containerFilter = string.IsNullOrWhiteSpace(parameters.ContainingType)
            ? null
            : parameters.ContainingType.Trim();

        return parameters.SymbolKind switch
        {
            "class" => root.DescendantNodes().OfType<ClassDeclarationSyntax>().SingleOrDefault(node => node.Identifier.ValueText == parameters.SymbolName),
            "record" => root.DescendantNodes().OfType<RecordDeclarationSyntax>().SingleOrDefault(node => node.Identifier.ValueText == parameters.SymbolName),
            "struct" => root.DescendantNodes().OfType<StructDeclarationSyntax>().SingleOrDefault(node => node.Identifier.ValueText == parameters.SymbolName),
            "interface" => root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().SingleOrDefault(node => node.Identifier.ValueText == parameters.SymbolName),
            "enum" => root.DescendantNodes().OfType<EnumDeclarationSyntax>().SingleOrDefault(node => node.Identifier.ValueText == parameters.SymbolName),
            "method" => FindMember(root.DescendantNodes().OfType<MethodDeclarationSyntax>(), parameters.SymbolName, containerFilter),
            "property" => FindMember(root.DescendantNodes().OfType<PropertyDeclarationSyntax>(), parameters.SymbolName, containerFilter),
            "field" => FindField(root, parameters.SymbolName, containerFilter),
            _ => throw new ArgumentException($"Unsupported symbolKind '{parameters.SymbolKind}'.")
        };
    }

    private static TMember? FindMember<TMember>(IEnumerable<TMember> members, string symbolName, string? containerFilter)
        where TMember : MemberDeclarationSyntax
    {
        var matches = members.Where(member =>
        {
            var name = member switch
            {
                BaseMethodDeclarationSyntax method => method switch
                {
                    MethodDeclarationSyntax md => md.Identifier.ValueText,
                    _ => string.Empty
                },
                PropertyDeclarationSyntax property => property.Identifier.ValueText,
                _ => string.Empty
            };

            if (name != symbolName)
            {
                return false;
            }

            if (containerFilter == null)
            {
                return true;
            }

            var parentType = member.Parent as TypeDeclarationSyntax;
            return parentType?.Identifier.ValueText == containerFilter;
        }).ToList();

        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new ArgumentException($"Found multiple matches for symbol '{symbolName}'. Specify containingType.")
        };
    }

    private static FieldDeclarationSyntax? FindField(SyntaxNode root, string symbolName, string? containerFilter)
    {
        var matches = root.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Where(field =>
            {
                var hasVariable = field.Declaration.Variables.Any(variable => variable.Identifier.ValueText == symbolName);
                if (!hasVariable)
                {
                    return false;
                }

                if (containerFilter == null)
                {
                    return true;
                }

                var parentType = field.Parent as TypeDeclarationSyntax;
                return parentType?.Identifier.ValueText == containerFilter;
            })
            .ToList();

        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new ArgumentException($"Found multiple field matches for '{symbolName}'. Specify containingType.")
        };
    }

    private static SyntaxNode ParseReplacementNode(string symbolKind, string newDeclaration)
    {
        var member = SyntaxFactory.ParseMemberDeclaration(newDeclaration);
        if (member == null)
        {
            throw new ArgumentException("newDeclaration could not be parsed as a valid C# declaration.");
        }

        return symbolKind switch
        {
            "class" when member is ClassDeclarationSyntax => member,
            "record" when member is RecordDeclarationSyntax => member,
            "struct" when member is StructDeclarationSyntax => member,
            "interface" when member is InterfaceDeclarationSyntax => member,
            "enum" when member is EnumDeclarationSyntax => member,
            "method" when member is MethodDeclarationSyntax => member,
            "property" when member is PropertyDeclarationSyntax => member,
            "field" when member is FieldDeclarationSyntax => member,
            _ => throw new ArgumentException($"newDeclaration does not match symbolKind '{symbolKind}'.")
        };
    }
}
