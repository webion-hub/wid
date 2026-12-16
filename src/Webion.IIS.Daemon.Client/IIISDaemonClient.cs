using Webion.IIS.Client.Apis;

namespace Webion.IIS.Client;

public interface IIISDaemonClient
{
    public IApplicationsApi Applications { get; }
    public ISitesApi Sites { get; }
    public IAppPoolsApi AppPools { get; }
    
    public Uri? BaseAddress { get; set; }

    /// <summary>
    /// Timeout of the underlying HTTP client. Set it before the first request.
    /// </summary>
    public TimeSpan Timeout { get; set; }
}