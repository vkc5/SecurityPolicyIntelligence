using System.Net.Http.Json;
using System.Text.Json;
using SecurityPolicy.Contracts.Responses;

namespace SecurityPolicy.Web.ApiClients;

public sealed record FoundationStatus(bool ApiAvailable, bool DatabaseReady);

public sealed class FoundationApiClient(HttpClient client, ILogger<FoundationApiClient> logger)
{
    public async Task<FoundationStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        bool live = await CheckAsync("health/live", cancellationToken);
        bool ready = live && await CheckAsync("health/ready", cancellationToken);
        return new FoundationStatus(live, ready);
    }

    private async Task<bool> CheckAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await client.GetAsync(path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("API health check {Endpoint} returned HTTP {StatusCode}",
                    path, (int)response.StatusCode);
                return false;
            }

            var health = await response.Content.ReadFromJsonAsync<HealthResponse>(cancellationToken);
            return health?.Status == "healthy";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("API health check {Endpoint} timed out", path);
            return false;
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("API health check {Endpoint} could not connect", path);
            return false;
        }
        catch (JsonException)
        {
            logger.LogWarning("API health check {Endpoint} returned an invalid response", path);
            return false;
        }
        catch (NotSupportedException)
        {
            logger.LogWarning("API health check {Endpoint} returned an unsupported response", path);
            return false;
        }
    }
}
