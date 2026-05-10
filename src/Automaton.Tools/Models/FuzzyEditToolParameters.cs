namespace Automaton.Tools.Models;

/// <summary>
/// Parameters for the fuzzy edit tool.
/// </summary>
public class FuzzyEditToolParameters
{
    /// <summary>
    /// The absolute path to the file to modify.
    /// </summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>
    /// The text to replace. Can be an approximate match.
    /// </summary>
    public string OldString { get; set; } = string.Empty;

    /// <summary>
    /// The replacement text.
    /// </summary>
    public string NewString { get; set; } = string.Empty;

    /// <summary>
    /// Maximum Levenshtein distance to allow for fuzzy matching.
    /// Default is 10.
    /// </summary>
    public int? MaxDistance { get; set; }

    /// <summary>
    /// If true and multiple fuzzy matches are found, replace all of them.
    /// </summary>
    public bool ReplaceAll { get; set; }

    /// <summary>
    /// If true, ignore whitespace differences when matching.
    /// </summary>
    public bool IgnoreWhitespace { get; set; }
}