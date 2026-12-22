namespace GexLevels;

public enum GexStatusTone
{
	Ok = 0,
	Stale = 1,
	Bad = 2
}

public sealed record GexStatusText(string Line1, string Line2, GexStatusTone Tone);

/// <summary>
/// Pure status-panel logic: decides the two lines and the tone, including the
/// warning for an old snapshot. It has no ATAS types, so it can be tested
/// with a simulated old timestamp.
/// </summary>
public static class GexStatus
{
	// The website publishes a new snapshot about once a minute. Older than this,
	// the levels no longer describe the current market.
	public const double MaxDataAgeSeconds = 180d;

	public static double AgeSeconds(long asOfMs, long nowMs)
	{
		if (asOfMs <= 0)
			return double.MaxValue;

		return Math.Max(0d, (nowMs - asOfMs) / 1000d);
	}

	public static bool IsDataStale(long asOfMs, long nowMs) =>
		AgeSeconds(asOfMs, nowMs) > MaxDataAgeSeconds;

	public static string AgeText(double seconds)
	{
		if (double.IsNaN(seconds) || seconds >= double.MaxValue)
			return "mucho";

		if (seconds < 120)
			return ((int)Math.Round(seconds)) + " s";

		if (seconds < 7200)
			return ((int)Math.Round(seconds / 60d)) + " min";

		return ((int)Math.Round(seconds / 3600d)) + " h";
	}

	public static GexStatusText Evaluate(
		bool instrumentSupported,
		bool isNq,
		bool hasState,
		string? error,
		string route,
		string scopeName,
		string expiry,
		string weightName,
		long dataAsOfMs,
		string timeText,
		string spotText,
		double secondsSinceSuccess,
		double staleAfterSeconds,
		long nowMs)
	{
		if (!instrumentSupported)
			return new GexStatusText(
				"GEX · abre un gráfico NQ, MNQ o NDX",
				"Los niveles de la web están en puntos de NDX.",
				GexStatusTone.Stale);

		if (!hasState)
		{
			if (!string.IsNullOrWhiteSpace(error))
				return new GexStatusText("GEX · sin datos de la web", error!, GexStatusTone.Bad);

			return new GexStatusText(
				"GEX · conectando con gexterm…",
				"NDX → " + (isNq ? "NQ" : "NDX"),
				GexStatusTone.Stale);
		}

		var line1 = $"GEX · {route} · {scopeName} {expiry} · {weightName}";
		var ageSeconds = AgeSeconds(dataAsOfMs, nowMs);

		// Requests keep working but the website stopped publishing new data:
		// the levels are old and must not look current.
		if (ageSeconds > MaxDataAgeSeconds)
			return new GexStatusText(
				line1,
				$"dato viejo · {timeText} ET · hace {AgeText(ageSeconds)} · la web no actualiza",
				GexStatusTone.Stale);

		if (!string.IsNullOrWhiteSpace(error))
			return new GexStatusText(line1, $"sin conexión · último dato {timeText} ET", GexStatusTone.Stale);

		if (secondsSinceSuccess > staleAfterSeconds)
			return new GexStatusText(line1, $"sin respuesta reciente · último dato {timeText} ET", GexStatusTone.Stale);

		return new GexStatusText(line1, $"recibido {timeText} ET · {spotText}", GexStatusTone.Ok);
	}
}
