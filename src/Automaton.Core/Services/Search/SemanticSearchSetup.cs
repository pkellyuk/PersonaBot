using Automaton.Core.ModelStudio;

namespace Automaton.Core.Services.Search;

/// <summary>
/// Builds the embedding client from what Model Studio has been told, in one place.
/// </summary>
/// <remarks>
/// <para>
/// Three processes need this - the desktop, the CLI when it is the master, and every
/// conversation host that answers a semantic search - and none of them should be reading a
/// config file's shape for itself.
/// </para>
/// <para>
/// Returning null is the ordinary case, not a failure: a machine with no embedding model chosen
/// has no semantic search, keyword search is unaffected, and the log says which of the two
/// reasons applied.
/// </para>
/// </remarks>
public static class SemanticSearchSetup
{
    /// <summary>
    /// The embedding client for the configured model, or null when none is configured or the
    /// settings cannot be read.
    /// </summary>
    public static IEmbeddingClient? TryCreateClient(ModelStudioConfig? config = null)
    {
        AutomatonDebug.Log("SemanticSearchSetup.TryCreateClient: Entry");
        try
        {
            config ??= new ModelStudioConfigService().Load();

            if (string.IsNullOrWhiteSpace(config.EmbeddingModel))
            {
                AutomatonDebug.Log("SemanticSearchSetup.TryCreateClient: Exit - no embedding model is set in Model Studio; search stays lexical");
                return null;
            }

            var contract = new EmbeddingContract(config.EmbeddingModel, config.EmbeddingDimension);
            var client = new LlamaEmbeddingClient(config.EmbeddingPort, contract);
            AutomatonDebug.Log($"SemanticSearchSetup.TryCreateClient: Exit - {contract.ModelName} on port {config.EmbeddingPort} at {contract.Dimensions} dims");
            return client;
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"SemanticSearchSetup.TryCreateClient: Exit - could not configure embeddings: {ex.Message}");
            return null;
        }
    }
}
