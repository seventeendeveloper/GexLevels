using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GexLevels;

public enum GexScope
{
	Latest = 0,
	Next = 1,
	ZeroDte = 2,
	Aggregate90d = 3
}

public enum GexWeight
{
	Volume = 0,
	OpenInterest = 1
}

public sealed class GexFutures
{
	public string? Symbol { get; set; }
	public double? Price { get; set; }
}

public sealed class GexProxy
{
	public string? Symbol { get; set; }
	public double? Scale { get; set; }
	public double? ModelSpot { get; set; }
}

public sealed class GexOptionRow
{
	public string? Exp { get; set; }
	public double? ExpiresAt { get; set; }
	public double? K { get; set; }
	public string? Type { get; set; }
	public double? Gamma { get; set; }
	public double? Oi { get; set; }
	public double? Vol { get; set; }
	public double? Iv { get; set; }
	public double? ModelIV { get; set; }
	public double? Forward { get; set; }
	public double? NativeStrike { get; set; }
	public string? UnderlyingSymbol { get; set; }
}

public sealed class GexChartSnapshot
{
	public string? Symbol { get; set; }
	public double? Spot { get; set; }
	public GexFutures? Futures { get; set; }
	public GexProxy? Proxy { get; set; }
	public long AsOf { get; set; }
	public string? SessionDay { get; set; }
	public string? CandleDay { get; set; }
	public string? ExpiryDay { get; set; }
	public double? StrikeWindow { get; set; }
	public double? OptionSpot { get; set; }
	public string? Source { get; set; }
	public bool NativeFuturesOptions { get; set; }
	public List<string>? Expirations { get; set; }
	public Dictionary<string, long>? ExpirationTimes { get; set; }
	public List<GexOptionRow>? Rows { get; set; }
}

public sealed class GexChartResponse
{
	public GexChartSnapshot? Chart { get; set; }
}

public sealed record GexResult
{
	public string Symbol { get; init; } = "NDX";
	public long AsOf { get; init; }
	public GexScope Scope { get; init; }
	public GexWeight Weight { get; init; }
	public string? Expiry { get; init; }
	public int Strikes { get; init; }
	public double Spot { get; init; }
	public double? FuturePrice { get; init; }
	public double? CallWall { get; init; }
	public double? PutWall { get; init; }
	public double? ZeroGamma { get; init; }
	public double? MajorPositive { get; init; }
	public double? MajorNegative { get; init; }
	public double NetGex { get; init; }
	public bool HasVolume { get; init; }
	public bool HasOpenInterest { get; init; }

	/// <summary>Net GEX of every strike, in dollars. The website draws these as bars.</summary>
	public IReadOnlyList<GexStrike> Distribution { get; init; } = Array.Empty<GexStrike>();
}

/// <summary>
/// Port of the classic GEX model used by gexterm.duckdns.org (market-math.js).
/// It reads one /api/chart snapshot and returns the same levels the website draws:
/// Call Wall, Put Wall, Zero Gamma and Major positive / negative.
/// </summary>
public static class GexCalculator
{
	private const double DayMs = 86_400_000d;
	private static readonly double[] QDiv = { 0.007 };

	public static GexResult Compute(GexChartSnapshot snap, GexScope scope, GexWeight weight)
	{
		if (snap.Rows is null || snap.Rows.Count == 0 || !(snap.Spot > 0))
			return Empty(snap, scope, weight);

		var result = ComputeCore(snap, scope, weight);

		// Live charts fall back to the first listed expiry when 0DTE is not listed yet.
		if (scope == GexScope.ZeroDte && result.Strikes == 0)
		{
			var latest = ComputeCore(snap, GexScope.Latest, weight);

			if (latest.Strikes > 0)
				return latest;

			var next = ComputeCore(snap, GexScope.Next, weight);

			if (next.Strikes > 0)
				return next;
		}

		return result;
	}

	private static GexResult ComputeCore(GexChartSnapshot snap, GexScope scope, GexWeight weight)
	{
		var spot = snap.Spot ?? 0d;
		var asOf = snap.AsOf > 0 ? snap.AsOf : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		var modelSpot = snap.OptionSpot ?? snap.Proxy?.ModelSpot ?? spot;
		var window = snap.StrikeWindow ?? 0.06;
		var symbol = string.IsNullOrWhiteSpace(snap.Symbol) ? "NDX" : snap.Symbol!;
		var expiryDay = snap.ExpiryDay ?? snap.SessionDay ?? EtDay(asOf);
		var exps = BuildExpirations(snap, asOf);
		var unit = modelSpot * modelSpot;
		var q = snap.NativeFuturesOptions || string.Equals(snap.Source, "Binance", StringComparison.OrdinalIgnoreCase)
			? 0.04
			: (string.Equals(symbol, "NDX", StringComparison.OrdinalIgnoreCase) ? QDiv[0] : 0.012);

		var byStrike = new SortedDictionary<double, StrikeBucket>();
		double netVol = 0d, netOi = 0d;
		var hasVolume = false;
		var hasOi = false;

		foreach (var row in snap.Rows!)
		{
			if (row.K is not double k || !(k > 0) || row.Type is null || row.Exp is null)
				continue;

			var ems = row.ExpiresAt ?? FallbackExpiryMs(row.Exp);

			if (!(ems > asOf))
				continue;

			var expIndex = exps.IndexOf(row.Exp);

			if (expIndex < 0)
				expIndex = FallbackExpIndex(snap, row.Exp, asOf);

			if (!InScope(scope, row.Exp, expIndex, expiryDay, (ems - asOf) / DayMs))
				continue;

			if (Math.Abs(k / spot - 1d) > window)
				continue;

			var oi = row.Oi ?? 0d;
			var vol = row.Vol ?? 0d;

			if (!(oi > 0d || vol > 0d))
				continue;

			var t = (ems - asOf) / (365d * DayMs);
			var gamma = row.Gamma is double rg && rg > 0d && double.IsFinite(rg)
				? rg
				: BlackScholesGamma(row, modelSpot, t, q, snap);

			if (!(gamma > 0d) || !double.IsFinite(gamma))
				continue;

			var sign = string.Equals(row.Type, "C", StringComparison.OrdinalIgnoreCase) ? 1d : -1d;
			var gOi = sign * gamma * oi * unit;
			var gVol = sign * gamma * vol * unit;

			netOi += gOi;
			netVol += gVol;
			hasVolume |= vol > 0d;
			hasOi |= row.Oi.HasValue;

			if (!byStrike.TryGetValue(k, out var bucket))
			{
				bucket = new StrikeBucket(k);
				byStrike.Add(k, bucket);
			}

			bucket.Vol += gVol;
			bucket.Oi += gOi;
			bucket.VolKnown |= row.Vol.HasValue;
			bucket.OiKnown |= row.Oi.HasValue;

			if (sign > 0d)
			{
				bucket.CallVol += gVol;
				bucket.CallOi += gOi;
			}
			else
			{
				bucket.PutVol -= gVol;
				bucket.PutOi -= gOi;
			}
		}

		if (byStrike.Count == 0)
			return Empty(snap, scope, weight) with { Expiry = exps.Count > 0 && scope != GexScope.Aggregate90d ? ScopeExpiry(exps, scope, expiryDay) : null };

		var strikes = byStrike.Values.ToList();
		var ks = strikes.Select(s => s.K).ToArray();
		var expiry = ScopeExpiry(exps, scope, expiryDay);
		var distribution = strikes.ConvertAll(s => new GexStrike(s.K, s.Vol, s.Oi));

		if (weight == GexWeight.Volume)
		{
			var values = strikes.Select(s => s.Vol).ToArray();
			var majors = Majors(strikes, s => s.Vol);
			var callWall = Majors(strikes, s => s.CallVol).Pos;
			var putWall = Majors(strikes, s => s.PutVol).Pos;

			return new GexResult
			{
				Symbol = symbol,
				AsOf = asOf,
				Scope = scope,
				Weight = weight,
				Expiry = expiry,
				Strikes = strikes.Count,
				Spot = spot,
				FuturePrice = snap.Futures?.Price,
				CallWall = callWall,
				PutWall = putWall,
				ZeroGamma = ZeroBetween(ks, values, majors.Neg, majors.Pos, spot),
				MajorPositive = majors.Pos,
				MajorNegative = majors.Neg,
				NetGex = netVol,
				HasVolume = hasVolume,
				HasOpenInterest = hasOi,
				Distribution = distribution
			};
		}
		else
		{
			var values = strikes.Select(s => s.Oi).ToArray();
			var majors = Majors(strikes, s => s.Oi);
			var callWall = Majors(strikes, s => s.CallOi).Pos;
			var putWall = Majors(strikes, s => s.PutOi).Pos;

			return new GexResult
			{
				Symbol = symbol,
				AsOf = asOf,
				Scope = scope,
				Weight = weight,
				Expiry = expiry,
				Strikes = strikes.Count,
				Spot = spot,
				FuturePrice = snap.Futures?.Price,
				CallWall = callWall,
				PutWall = putWall,
				ZeroGamma = ZeroBetween(ks, values, majors.Neg, majors.Pos, spot),
				MajorPositive = majors.Pos,
				MajorNegative = majors.Neg,
				NetGex = netOi,
				HasVolume = hasVolume,
				HasOpenInterest = hasOi,
				Distribution = distribution
			};
		}
	}

	private static GexResult Empty(GexChartSnapshot snap, GexScope scope, GexWeight weight) => new()
	{
		Symbol = string.IsNullOrWhiteSpace(snap.Symbol) ? "NDX" : snap.Symbol!,
		AsOf = snap.AsOf,
		Scope = scope,
		Weight = weight,
		Spot = snap.Spot ?? 0d,
		FuturePrice = snap.Futures?.Price
	};

	private static bool InScope(GexScope scope, string exp, int expIndex, string expiryDay, double dte) => scope switch
	{
		GexScope.ZeroDte => string.Equals(exp, expiryDay, StringComparison.Ordinal),
		GexScope.Latest => expIndex == 0,
		GexScope.Next => expIndex == 1,
		_ => dte <= 105d
	};

	private static string? ScopeExpiry(List<string> exps, GexScope scope, string expiryDay)
	{
		if (exps.Count == 0)
			return null;

		return scope switch
		{
			GexScope.ZeroDte => exps.Contains(expiryDay) ? expiryDay : null,
			GexScope.Next => exps.Count > 1 ? exps[1] : null,
			_ => exps[0]
		};
	}

	private static List<string> BuildExpirations(GexChartSnapshot snap, long asOf)
	{
		// Same order and filter as prep() in market-math.js: expirations whose time is still in the future.
		if (snap.Expirations is { Count: > 0 })
		{
			var list = new List<string>(snap.Expirations.Count);

			foreach (var exp in snap.Expirations)
			{
				var ms = snap.ExpirationTimes is not null && snap.ExpirationTimes.TryGetValue(exp, out var t)
					? t
					: FallbackExpiryMs(exp);

				if (ms > asOf)
					list.Add(exp);
			}

			if (list.Count > 0)
				return list;
		}

		return snap.Rows is null
			? new List<string>()
			: snap.Rows
				.Where(r => r.Exp is not null && (r.ExpiresAt ?? FallbackExpiryMs(r.Exp)) > asOf)
				.Select(r => r.Exp!)
				.Distinct()
				.OrderBy(e => e, StringComparer.Ordinal)
				.ToList();
	}

	private static int FallbackExpIndex(GexChartSnapshot snap, string exp, long asOf)
	{
		if (snap.Rows is null)
			return -1;

		var list = snap.Rows
			.Where(r => r.Exp is not null && (r.ExpiresAt ?? FallbackExpiryMs(r.Exp)) > asOf)
			.Select(r => r.Exp!)
			.Distinct()
			.OrderBy(e => e, StringComparer.Ordinal)
			.ToList();

		return list.IndexOf(exp);
	}

	private static double BlackScholesGamma(GexOptionRow row, double modelSpot, double t, double q, GexChartSnapshot snap)
	{
		var iv = (row.Iv ?? 0d) > 3d ? (row.Iv ?? 0d) / 100d : (row.Iv ?? 0d);
		var modelIv = row.ModelIV ?? iv;
		var forward = row.Forward ?? modelSpot;
		var strike = row.NativeStrike ?? row.K ?? 0d;

		if (!(modelIv > 0.005 && modelIv <= 3d && forward > 0d && strike > 0d && t > 0d))
			return 0d;

		var r = string.Equals(snap.Source, "Binance", StringComparison.OrdinalIgnoreCase) ? 0d : 0.04d;
		var st = modelIv * Math.Sqrt(t);
		var d1 = (Math.Log(forward / strike) + (r - q + 0.5 * modelIv * modelIv) * t) / st;
		var eq = Math.Exp(-q * t);
		var nd = Math.Exp(-0.5 * d1 * d1) / Math.Sqrt(2d * Math.PI);

		return eq * nd / (forward * st);
	}

	private static (double? Pos, double? Neg) Majors(List<StrikeBucket> strikes, Func<StrikeBucket, double> value)
	{
		StrikeBucket? pos = null, neg = null;

		foreach (var s in strikes)
		{
			var v = value(s);

			if (v > 0d && (pos is null || v > value(pos)))
				pos = s;

			if (v < 0d && (neg is null || v < value(neg)))
				neg = s;
		}

		return (pos?.K, neg?.K);
	}

	/// <summary>
	/// Monotone cubic (PCHIP) zero crossing, ported from zeroBetween() in market-math.js.
	/// Returns the crossing nearest to the spot between the major negative and positive strikes.
	/// </summary>
	private static double? ZeroBetween(double[] ks, double[] vals, double? k1, double? k2, double spot)
	{
		if (k1 is null || k2 is null || ks.Length < 2)
			return null;

		var n = ks.Length;
		var gaps = new double[n - 1];
		var slopes = new double[n - 1];

		for (var i = 0; i < n - 1; i++)
		{
			gaps[i] = ks[i + 1] - ks[i];
			slopes[i] = gaps[i] == 0d ? 0d : (vals[i + 1] - vals[i]) / gaps[i];
		}

		var tangents = new double[n];
		tangents[0] = Endpoint(gaps[0], n > 2 ? gaps[1] : null, slopes[0], n > 2 ? slopes[1] : null);

		for (var i = 1; i < n - 1; i++)
		{
			var a = slopes[i - 1];
			var b = slopes[i];
			var w1 = 2d * gaps[i] + gaps[i - 1];
			var w2 = gaps[i] + 2d * gaps[i - 1];
			tangents[i] = a * b > 0d ? (w1 + w2) / (w1 / a + w2 / b) : 0d;
		}

		tangents[n - 1] = Endpoint(gaps[n - 2], n > 2 ? gaps[n - 3] : null, slopes[n - 2], n > 2 ? slopes[n - 3] : null);

		double? best = null;
		var lowK = Math.Min(k1.Value, k2.Value);
		var highK = Math.Max(k1.Value, k2.Value);

		void Consider(double x)
		{
			if (best is null || Math.Abs(x - spot) < Math.Abs(best.Value - spot))
				best = x;
		}

		for (var i = 0; i < n - 1; i++)
		{
			if (ks[i] < lowK || ks[i + 1] > highK)
				continue;

			var a = vals[i];
			var b = vals[i + 1];

			if (i > 0 && a == 0d && vals[i - 1] * b < 0d)
				Consider(ks[i]);

			if (!(a * b < 0d))
				continue;

			double lo = 0d, hi = 1d;

			for (var step = 0; step < 40; step++)
			{
				var t = (lo + hi) / 2d;
				var t2 = t * t;
				var value = (2d * t - 3d) * t2 * a + a + ((t - 2d) * t + 1d) * t * gaps[i] * tangents[i]
					+ (3d - 2d * t) * t2 * b + (t - 1d) * t2 * gaps[i] * tangents[i + 1];

				if (Math.Sign(value) == Math.Sign(a))
					lo = t;
				else
					hi = t;
			}

			Consider(ks[i] + (lo + hi) * gaps[i] / 2d);
		}

		return best;
	}

	private static double Endpoint(double h, double? next, double d, double? nextD)
	{
		if (next is null || nextD is null)
			return d;

		var m = ((2d * h + next.Value) * d - h * nextD.Value) / (h + next.Value);

		if (Math.Sign(m) != Math.Sign(d))
			return 0d;

		return Math.Sign(d) != Math.Sign(nextD.Value) && Math.Abs(m) > 3d * Math.Abs(d)
			? 3d * d
			: m;
	}

	public static string EtDay(long unixMs)
	{
		try
		{
			var tz = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
			var et = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime, tz);

			return et.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		}
		catch
		{
			return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		}
	}

	public static DateTime EtTime(long unixMs)
	{
		try
		{
			var tz = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

			return TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime, tz);
		}
		catch
		{
			return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime;
		}
	}

	private static double FallbackExpiryMs(string exp)
	{
		if (!DateTime.TryParseExact(exp, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
			return 0d;

		try
		{
			var tz = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
			var local = DateTime.SpecifyKind(date.AddHours(16), DateTimeKind.Unspecified);
			var utc = TimeZoneInfo.ConvertTimeToUtc(local, tz);

			return new DateTimeOffset(utc).ToUnixTimeMilliseconds();
		}
		catch
		{
			return new DateTimeOffset(date.AddHours(21), TimeSpan.Zero).ToUnixTimeMilliseconds();
		}
	}

	private sealed class StrikeBucket
	{
		public StrikeBucket(double k) => K = k;

		public double K { get; }
		public double Vol { get; set; }
		public double Oi { get; set; }
		public double CallVol { get; set; }
		public double CallOi { get; set; }
		public double PutVol { get; set; }
		public double PutOi { get; set; }
		public bool VolKnown { get; set; }
		public bool OiKnown { get; set; }
	}
}

public static class GexJson
{
	public static readonly JsonSerializerOptions Options = new()
	{
		PropertyNameCaseInsensitive = true,
		NumberHandling = JsonNumberHandling.AllowReadingFromString
	};
}
