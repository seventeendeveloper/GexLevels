using System.Text.Json;
using GexLevels;

var failures = 0;
var checks = 0;

void Check(string name, bool condition, string? detail = null)
{
	checks++;

	if (!condition)
	{
		failures++;
		Console.WriteLine($"FAIL {name}{(detail is null ? "" : " :: " + detail)}");
	}
}

void Near(string name, double? actual, double expected, double tolerance = 1e-9)
{
	var ok = actual is double value && Math.Abs(value - expected) <= tolerance * Math.Max(1d, Math.Abs(expected));
	Check(name, ok, $"expected {expected:R}, got {(actual is null ? "null" : actual.Value.ToString("R"))}");
}

var fixturePath = Path.Combine(AppContext.BaseDirectory, "fixtures", "snapshot_trimmed.json");
using var doc = JsonDocument.Parse(File.ReadAllText(fixturePath));
var response = doc.RootElement.Deserialize<GexChartResponse>(GexJson.Options);
var snap = response!.Chart!;

// Expected values come from running the website's own market-math.js (GM.classic) on the same snapshot.
var latestVol = GexCalculator.Compute(snap, GexScope.Latest, GexWeight.Volume);
Check("latest/vol expiry", latestVol.Expiry == "2026-12-21", latestVol.Expiry);
Check("latest/vol strikes", latestVol.Strikes == 108, latestVol.Strikes.ToString());
Near("latest/vol callWall", latestVol.CallWall, 27850d);
Near("latest/vol putWall", latestVol.PutWall, 27800d);
Near("latest/vol zero", latestVol.ZeroGamma, 27793.963899409377d);
Near("latest/vol pos", latestVol.MajorPositive, 27850d);
Near("latest/vol neg", latestVol.MajorNegative, 27740d);
Near("latest/vol net", latestVol.NetGex, 28751067344.562817d);

var latestOi = GexCalculator.Compute(snap, GexScope.Latest, GexWeight.OpenInterest);
Check("latest/oi strikes", latestOi.Strikes == 108, latestOi.Strikes.ToString());
Near("latest/oi callWall", latestOi.CallWall, 27850d);
Near("latest/oi putWall", latestOi.PutWall, 27850d);
Near("latest/oi zero", latestOi.ZeroGamma, 27722.687647656916d);
Near("latest/oi pos", latestOi.MajorPositive, 27840d);
Near("latest/oi neg", latestOi.MajorNegative, 27720d);
Near("latest/oi net", latestOi.NetGex, 807421452.327797d);

var nextVol = GexCalculator.Compute(snap, GexScope.Next, GexWeight.Volume);
Check("next/vol expiry", nextVol.Expiry == "2026-12-22", nextVol.Expiry);
Check("next/vol strikes", nextVol.Strikes == 94, nextVol.Strikes.ToString());
Near("next/vol callWall", nextVol.CallWall, 27890d);
Near("next/vol putWall", nextVol.PutWall, 27830d);
Near("next/vol zero", nextVol.ZeroGamma, 27839.045814967518d);
Near("next/vol pos", nextVol.MajorPositive, 27890d);
Near("next/vol neg", nextVol.MajorNegative, 27600d);

var nextOi = GexCalculator.Compute(snap, GexScope.Next, GexWeight.OpenInterest);
Near("next/oi callWall", nextOi.CallWall, 28050d);
Near("next/oi putWall", nextOi.PutWall, 27700d);
Near("next/oi zero", nextOi.ZeroGamma, 27794.72265201403d);
Near("next/oi pos", nextOi.MajorPositive, 28050d);
Near("next/oi neg", nextOi.MajorNegative, 27650d);

var dteVol = GexCalculator.Compute(snap, GexScope.ZeroDte, GexWeight.Volume);
Near("0dte/vol zero", dteVol.ZeroGamma, 27793.963899409377d);
Near("0dte/vol callWall", dteVol.CallWall, 27850d);

// NDX -> NQ projection used by the web on an NQ chart: level + (NQ price - NDX spot).
var basis = (snap.Futures?.Price ?? 0d) - snap.Spot!.Value;
Near("NDX->NQ basis", basis, 295.16d, 1e-6);
Near("projected zero gamma", latestVol.ZeroGamma + basis, 28089.123899409377d, 1e-6);
Near("projected call wall", latestVol.CallWall + basis, 28145.16d, 1e-6);
Near("projected put wall", latestVol.PutWall + basis, 28095.16d, 1e-6);

// Status panel: the stale-data warning must fire from a simulated old snapshot.
var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

GexStatusText Status(long asOfMs, bool hasState = true, string? error = null, double secondsSinceSuccess = 1d) =>
	GexStatus.Evaluate(true, true, hasState, error, "NDX→NQ", "latest", "12/21", "VOL",
		asOfMs, "6:26:31 PM", "28,248.50", secondsSinceSuccess, 45d, nowMs);

var fresh = Status(nowMs - 20_000);
Check("status fresh tone", fresh.Tone == GexStatusTone.Ok, fresh.Tone.ToString());
Check("status fresh route", fresh.Line1.Contains("NDX→NQ"), fresh.Line1);
Check("status fresh text", fresh.Line2 == "recibido 6:26:31 PM ET · 28,248.50", fresh.Line2);
Check("status fresh no warning", !fresh.Line2.Contains("dato viejo"), fresh.Line2);

// Simulated old snapshot: requests work, the website stopped publishing 10 minutes ago.
var old = Status(nowMs - 600_000);
Check("status old tone", old.Tone == GexStatusTone.Stale, old.Tone.ToString());
Check("status old warns", old.Line2.Contains("dato viejo"), old.Line2);
Check("status old age", old.Line2.Contains("hace 10 min"), old.Line2);
Check("status old keeps time", old.Line2.Contains("6:26:31 PM ET"), old.Line2);
Check("status old says web stuck", old.Line2.Contains("la web no actualiza"), old.Line2);
Check("status old keeps header", old.Line1.Contains("GEX · NDX→NQ"), old.Line1);

// Missing timestamp from the website must not pass as fresh.
var missing = Status(0);
Check("status missing timestamp warns", missing.Tone == GexStatusTone.Stale && missing.Line2.Contains("dato viejo"), missing.Line2);

Check("status just over limit", Status(nowMs - 181_000).Tone == GexStatusTone.Stale);
Check("status inside limit", Status(nowMs - 175_000).Tone == GexStatusTone.Ok, Status(nowMs - 175_000).Line2);
Check("IsDataStale old", GexStatus.IsDataStale(nowMs - 181_000, nowMs));
Check("IsDataStale fresh", !GexStatus.IsDataStale(nowMs - 60_000, nowMs));
Check("IsDataStale missing", GexStatus.IsDataStale(0, nowMs));
Check("AgeText minutes", GexStatus.AgeText(600) == "10 min", GexStatus.AgeText(600));
Check("AgeText hours", GexStatus.AgeText(7300) == "2 h", GexStatus.AgeText(7300));

var offline = Status(nowMs - 30_000, error: "Sin conexión con la web");
Check("status offline", offline.Tone == GexStatusTone.Stale && offline.Line2.Contains("sin conexión"), offline.Line2);

var waiting = Status(0, hasState: false);
Check("status connecting", waiting.Line1.Contains("conectando"), waiting.Line1);

var failed = Status(0, hasState: false, error: "Sin conexión con la web");
Check("status no data bad", failed.Tone == GexStatusTone.Bad && failed.Line1.Contains("sin datos"), failed.Line1);

var wrongInstrument = GexStatus.Evaluate(false, false, true, null, "NDX→NQ", "latest", "12/21", "VOL",
	nowMs - 1_000, "6:26:31 PM", "1", 1d, 45d, nowMs);
Check("status wrong instrument", wrongInstrument.Line1.Contains("NQ, MNQ o NDX"), wrongInstrument.Line1);

// Significant GEX levels: the green and red bars of the website.
Check("distribution size", latestVol.Distribution.Count == latestVol.Strikes, $"{latestVol.Distribution.Count} vs {latestVol.Strikes}");

var topPick = GexLevelPicker.Pick(latestVol.Distribution, true, 1, 1d, null);
Check("pick top is call wall", topPick.Count == 1 && topPick[0].Strike == 27850d, topPick.Count == 0 ? "empty" : topPick[0].Strike.ToString());
Check("pick top positive", topPick.Count == 1 && topPick[0].IsPositive);

var topThree = GexLevelPicker.Pick(latestVol.Distribution, true, 3, 0.25d, null);
Check("pick count", topThree.Count == 3, topThree.Count.ToString());
Check("pick sorted by magnitude", Math.Abs(topThree[0].Value) >= Math.Abs(topThree[1].Value) && Math.Abs(topThree[1].Value) >= Math.Abs(topThree[2].Value));
Check("pick unique strikes", topThree.Select(p => p.Strike).Distinct().Count() == topThree.Count);
Check("pick volume and oi differ", GexLevelPicker.Pick(latestOi.Distribution, false, 3, 0.25d, null).Count == 3);

var synthetic = new[]
{
	new GexStrike(100d, 100d, 10d),
	new GexStrike(110d, 90d, 5d),
	new GexStrike(120d, 80d, 5d),
	new GexStrike(90d, -120d, -5d)
};

var firstPick = GexLevelPicker.Pick(synthetic, true, 2, 0.5d, null);
Check("pick synthetic top two", firstPick.Count == 2 && firstPick[0].Strike == 90d && firstPick[1].Strike == 100d,
	string.Join(",", firstPick.Select(p => p.Strike)));
Check("pick negative side", firstPick.Count == 2 && !firstPick[0].IsPositive);

// A level that was on screen stays while it is above the relaxed cut, even if a
// weaker strike falls out of the top positions.
var held = GexLevelPicker.Pick(
	new[] { new GexStrike(90d, -120d, 0d), new GexStrike(100d, 100d, 0d), new GexStrike(110d, 55d, 0d), new GexStrike(120d, 80d, 0d) },
	true, 2, 0.5d, firstPick);
Check("pick keeps level", held.Any(p => p.Strike == 110d) || held.Any(p => p.Strike == 90d), string.Join(",", held.Select(p => p.Strike)));
Check("pick keeps count", held.Count == 2, held.Count.ToString());

var dropped = GexLevelPicker.Pick(
	new[] { new GexStrike(90d, -30d, 0d), new GexStrike(100d, 100d, 0d), new GexStrike(120d, 95d, 0d) },
	true, 2, 0.5d, firstPick);
Check("pick drops weak", dropped.All(p => p.Strike != 90d), string.Join(",", dropped.Select(p => p.Strike)));
Check("pick threshold filters", GexLevelPicker.Pick(synthetic, true, 5, 0.95d, null).Count == 1);
Check("pick empty distribution", GexLevelPicker.Pick(null, true, 3, 0.25d, null).Count == 0);

// Levels a few points apart must not draw on top of each other.
var close = new[]
{
	new GexStrike(28193d, 124e6, 0d),
	new GexStrike(28183d, 137e6, 0d),
	new GexStrike(28000d, 50e6, 0d)
};
var spaced = GexLevelPicker.Pick(close, true, 3, 0.25d, null, 0.0015d);
Check("pick gap removes double line", spaced.Count == 2 && spaced.Count(p => p.Strike > 28100d) == 1,
	string.Join(",", spaced.Select(p => p.Strike)));
Check("pick gap keeps strongest", spaced.Any(p => p.Strike == 28183d), string.Join(",", spaced.Select(p => p.Strike)));
Check("pick no gap keeps both", GexLevelPicker.Pick(close, true, 3, 0.25d, null, 0d).Count == 3);
Check("pick zero values ignored", GexLevelPicker.Pick(new[] { new GexStrike(100d, 0d, 0d) }, true, 3, 0.25d, null).Count == 0);

// Divergent profile: normalized to the biggest absolute value, clipped to the room.
var profile = GexProfile.Build(synthetic, true);
Check("profile size", profile.Count == 4, profile.Count.ToString());
Check("profile max share is one", profile.Count > 0 && Math.Abs(profile.Max(p => p.Share) - 1d) < 1e-9,
	profile.Count == 0 ? "empty" : profile.Max(p => p.Share).ToString("R"));
Check("profile keeps both signs", profile.Any(p => p.Value > 0d) && profile.Any(p => p.Value < 0d));
Check("profile largest bar full width", Math.Abs(GexProfile.PixelWidth(1d, 120, 500) - 120d) < 1e-9);
Check("profile half share", Math.Abs(GexProfile.PixelWidth(0.5d, 120, 500) - 60d) < 1e-9);
Check("profile clips to room", Math.Abs(GexProfile.PixelWidth(1d, 400, 50) - 50d) < 1e-9);
Check("profile zero share", GexProfile.PixelWidth(0d, 120, 500) == 0d);
Check("profile negative share", GexProfile.PixelWidth(-0.5d, 120, 500) == 0d);
Check("profile no room", GexProfile.PixelWidth(1d, 120, 0) == 0d);
Check("profile empty", GexProfile.Build(null, true).Count == 0);
Check("profile zero values", GexProfile.Build(new[] { new GexStrike(100d, 0d, 0d) }, true).Count == 0);
Check("profile oi uses oi", GexProfile.Build(synthetic, false).Count == 4);
Check("profile share always positive", profile.All(p => p.Share > 0d && p.Share <= 1d));

if (args.Contains("--live"))
{
	using var client = new GexClient();
	var liveResponse = await client.FetchChartAsync("NDX", 0, CancellationToken.None);
	var live = liveResponse?.Chart;
	Check("live chart present", live is not null && live.Rows is { Count: > 0 });

	if (live is not null)
	{
		var liveResult = GexCalculator.Compute(live, GexScope.Latest, GexWeight.Volume);
		var basisLive = (live.Futures?.Price ?? 0d) - (live.Spot ?? 0d);
		Check("live strikes", liveResult.Strikes > 0, liveResult.Strikes.ToString());
		Check("live zero gamma", liveResult.ZeroGamma is > 0d);
		Check("live call wall", liveResult.CallWall is > 0d);
		Check("live put wall", liveResult.PutWall is > 0d);
		Console.WriteLine($"live NDX spot={live.Spot:F2} NQ={live.Futures?.Price:F2} basis={basisLive:F2} expiry={liveResult.Expiry} strikes={liveResult.Strikes}");
		Console.WriteLine($"live NDX levels: callWall={liveResult.CallWall:F2} putWall={liveResult.PutWall:F2} zero={liveResult.ZeroGamma:F2}");
		Console.WriteLine($"live NQ projected: callWall={liveResult.CallWall + basisLive:F2} putWall={liveResult.PutWall + basisLive:F2} zero={liveResult.ZeroGamma + basisLive:F2}");

		var incremental = await client.FetchChartAsync("NDX", live.AsOf, CancellationToken.None);
		Check("live incremental chart", incremental?.Chart is not null && incremental.Chart.Rows is { Count: > 0 });
	}
}

Console.WriteLine($"passed checks: {checks - failures}, failed: {failures}");
return failures == 0 ? 0 : 1;
