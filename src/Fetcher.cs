namespace QuotaBar;

internal static class Fetcher
{
    /// <summary>Queries all enabled providers in parallel. Never throws; failures become ProviderResult.Error.</summary>
    public static async Task<ProviderResult[]> FetchAllAsync(IProvider[] providers)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await Task.WhenAll(providers.Select(async p =>
        {
            if (Settings.IsHidden(p.Name)) return ProviderResult.Fail(p.Name, "hidden");
            try { return await Task.Run(() => p.FetchAsync(cts.Token)); }
            catch (OperationCanceledException) { return ProviderResult.Fail(p.Name, "Timed out"); }
            catch (HttpRequestException) { return ProviderResult.Fail(p.Name, "Network error"); }
            catch (Exception e) { return ProviderResult.Fail(p.Name, "Error: " + e.GetType().Name); }
        }));
    }
}
