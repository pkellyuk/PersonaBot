namespace Automaton.Tools.Models;

public class UiTreeGetToolParameters
{
}

public class UiWidgetCreateToolParameters
{
    public string Id { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? Title { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public bool? IsChecked { get; set; }
    public bool? IsReadOnly { get; set; }
}

public class UiWidgetUpdateToolParameters
{
    public string Id { get; set; } = string.Empty;
    public string? Text { get; set; }
    public string? Title { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public bool? IsChecked { get; set; }
    public bool? IsReadOnly { get; set; }
}

public class UiWidgetRemoveToolParameters
{
    public string Id { get; set; } = string.Empty;
}
