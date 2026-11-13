namespace PersonaBot;

/// <summary>
/// The product's public name. Code, folders, the data directory and saved sessions keep the
/// internal name PersonaBot; everything a person reads (window titles, the chat, the AI's own
/// introduction) uses this.
/// </summary>
public static class Brand
{
    public const string Name = "PersonaBot";
    public const string Tagline = "Website tester";
    public const string WindowTitle = Name + " · " + Tagline;
}
