using System.Threading;
using System.Threading.Tasks;

namespace Automaton.Core.Interfaces;

public interface IExternalStorageAccessService
{
    Task EnsureDownloadFolderAccessAsync(CancellationToken cancellationToken = default);
}
