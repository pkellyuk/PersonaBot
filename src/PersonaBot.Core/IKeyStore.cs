namespace PersonaBot;

/// <summary>Protects application credentials at rest using the platform’s credential store.</summary>
public interface IKeyStore
{
    string Protect(string plain);
    string Unprotect(string protectedValue);
}
