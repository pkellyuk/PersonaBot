using System.Text.Json.Serialization;

namespace Automaton.Tools.Models;

public class CSharpAstEditToolParameters
{
    [JsonPropertyName("filePath")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("symbolKind")]
    public string SymbolKind { get; set; } = string.Empty;

    [JsonPropertyName("symbolName")]
    public string SymbolName { get; set; } = string.Empty;

    [JsonPropertyName("newDeclaration")]
    public string NewDeclaration { get; set; } = string.Empty;

    [JsonPropertyName("containingType")]
    public string? ContainingType { get; set; }
}
