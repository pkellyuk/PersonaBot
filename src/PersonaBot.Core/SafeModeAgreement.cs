namespace PersonaBot;

public static class SafeModeAgreement
{
    public const string Warning = "WITH SAFE MODE OFF IT IS YOUR RESPONSIBILITY TO MONITOR THE ACTION OF PERSONABOT AND ENSURE PROMPTS DO NOT CAUSE ANY DAMAGE, LOSS OF DATA OR PERFORM ANY ACTION THAT COULD BE ILLEGAL";
    public const string TermsUrl = "https://personabot.uk/terms.html";

    public static string Description => Loc.Text("With Safe mode off, PersonaBot can take instructions to send messages, submit forms, or edit or delete data using your connected accounts. Changes can affect live systems and may be permanent.");
    public static string Timing => Loc.Text("Safe mode changes the agent’s instructions from its next model request. An action already in progress can finish. Your statutory rights still apply.");
}
