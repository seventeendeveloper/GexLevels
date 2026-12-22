using System.Net.Http;
using System.Text.Json;

namespace GexLevels;

/// <summary>
/// HTTP client for the JSON endpoints used by gexterm.duckdns.org.
/// Each poll asks only for snapshots after the last timestamp we saw.
/// </summary>
public sealed class GexClient : IDisposable
{
	private const string BaseUrl = "https://gexterm.duckdns.org";
	private readonly HttpClient _http;

	public GexClient()
	{
		_http = new HttpClient
		{
			BaseAddress = new Uri(BaseUrl),
			Timeout = TimeSpan.FromSeconds(40)
		};
		_http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ATAS-GexLevels/1.0");
		_http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
	}

	public async Task<GexChartResponse?> FetchChartAsync(string symbol, long afterMs, CancellationToken cancellationToken)
	{
		var uri = $"/api/chart?symbol={Uri.EscapeDataString(symbol)}&after={afterMs}";

		using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
		response.EnsureSuccessStatusCode();

		await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);

		return await JsonSerializer.DeserializeAsync<GexChartResponse>(stream, GexJson.Options, cancellationToken);
	}

	public void Dispose() => _http.Dispose();
}
