namespace GexLevels;

/// <summary>
/// One horizontal bar of the GEX profile: the net GEX of a strike and its share
/// of the largest absolute value (0..1). Pure data, no ATAS types.
/// </summary>
public sealed record GexProfileBar(double Strike, double Value, double Share);

/// <summary>
/// Builds the normalized profile that the indicator draws as a divergent
/// histogram. Positive values are calls / positive gamma, negative values are
/// puts / negative gamma. Widths are relative to the biggest absolute value, so
/// no bar can leave the chart area.
/// </summary>
public static class GexProfile
{
	public static List<GexProfileBar> Build(IReadOnlyList<GexStrike>? distribution, bool useVolume)
	{
		var result = new List<GexProfileBar>();

		if (distribution is null || distribution.Count == 0)
			return result;

		var maxAbs = 0d;

		foreach (var strike in distribution)
		{
			var value = useVolume ? strike.NetVolume : strike.NetOpenInterest;

			if (double.IsFinite(value))
				maxAbs = Math.Max(maxAbs, Math.Abs(value));
		}

		// Nothing to scale against: an empty profile avoids a division by zero.
		if (!(maxAbs > 0d))
			return result;

		foreach (var strike in distribution)
		{
			var value = useVolume ? strike.NetVolume : strike.NetOpenInterest;

			if (!double.IsFinite(value) || value == 0d)
				continue;

			result.Add(new GexProfileBar(strike.Strike, value, Math.Abs(value) / maxAbs));
		}

		return result;
	}

	/// <summary>
	/// Pixel width of a bar. It never exceeds the configured maximum width or the
	/// room left on that side of the axis, and it is zero for an invalid share.
	/// </summary>
	public static double PixelWidth(double share, int maxBarWidth, int available)
	{
		if (!(share > 0d) || !double.IsFinite(share))
			return 0d;

		var limit = Math.Max(0, available);
		var width = Math.Abs(share) * Math.Max(0, maxBarWidth);

		return Math.Clamp(width, 0d, limit);
	}
}
