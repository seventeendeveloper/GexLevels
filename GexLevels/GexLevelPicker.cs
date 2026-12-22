namespace GexLevels;

/// <summary>Net GEX of one strike, in dollars, for volume and open interest.</summary>
public sealed record GexStrike(double Strike, double NetVolume, double NetOpenInterest);

/// <summary>One strike chosen as a significant level.</summary>
public sealed record GexLevelPick(double Strike, double Value, bool IsPositive);

/// <summary>
/// Chooses the strikes with the largest GEX, the green and red bars of the website.
/// It keeps a level that was already shown until it falls clearly below the cut,
/// so the selection does not jump between two similar strikes on every update.
/// No ATAS types, so it is tested with fixed distributions.
/// </summary>
public static class GexLevelPicker
{
	public const int MaxLevels = 10;

	// An old level stays while it is above this share of the entry cut (20% slack).
	private const double KeepSlack = 0.8d;

	/// <param name="minGapShare">
	/// Minimum distance between two kept levels, as a share of the strike price.
	/// It stops two strikes a few points apart from drawing as a double line.
	/// </param>
	public static List<GexLevelPick> Pick(
		IReadOnlyList<GexStrike>? distribution,
		bool useVolume,
		int count,
		double minShare,
		IReadOnlyList<GexLevelPick>? previous,
		double minGapShare = 0d)
	{
		var result = new List<GexLevelPick>();

		if (distribution is null || distribution.Count == 0)
			return result;

		var limit = Math.Clamp(count, 1, MaxLevels);
		var share = Math.Clamp(minShare, 0d, 1d);
		var candidates = new List<GexLevelPick>(distribution.Count);
		var max = 0d;

		foreach (var strike in distribution)
		{
			var value = useVolume ? strike.NetVolume : strike.NetOpenInterest;

			if (!double.IsFinite(value) || value == 0d)
				continue;

			candidates.Add(new GexLevelPick(strike.Strike, value, value > 0d));
			max = Math.Max(max, Math.Abs(value));
		}

		if (candidates.Count == 0 || !(max > 0d))
			return result;

		var floor = max * share;
		var keepFloor = floor * KeepSlack;
		var gap = Math.Max(0d, minGapShare);
		var keep = new List<double>();
		var used = new List<double>(limit);

		// A level already on screen stays while it is above the relaxed cut.
		if (previous is not null)
		{
			foreach (var old in previous)
			{
				var match = candidates.Find(c => Math.Abs(c.Strike - old.Strike) < 0.0001d);

				if (match is null || Math.Abs(match.Value) < keepFloor)
					continue;

				keep.Add(match.Strike);
			}
		}

		// Strongest first, so a far level never beats a nearer strong one.
		candidates.Sort((a, b) => Math.Abs(b.Value).CompareTo(Math.Abs(a.Value)));

		foreach (var candidate in candidates)
		{
			if (result.Count >= limit)
				break;

			var magnitude = Math.Abs(candidate.Value);

			if (magnitude < floor && !Contains(keep, candidate.Strike))
				continue;

			if (Contains(used, candidate.Strike))
				continue;

			var minGap = Math.Abs(candidate.Strike) * gap;
			var tooClose = false;

			foreach (var strike in used)
			{
				if (Math.Abs(strike - candidate.Strike) < minGap)
				{
					tooClose = true;
					break;
				}
			}

			if (tooClose)
				continue;

			result.Add(candidate);
			used.Add(candidate.Strike);
		}

		return result;
	}

	private static bool Contains(List<double> values, double target)
	{
		foreach (var value in values)
		{
			if (Math.Abs(value - target) < 0.0001d)
				return true;
		}

		return false;
	}
}
