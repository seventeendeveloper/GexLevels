using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using Color = System.Drawing.Color;

namespace GexLevels;

/// <summary>
/// Projects the GEX levels of gexterm.duckdns.org on the ATAS price chart.
/// It reads the same public JSON the website uses, calculates Call Wall, Put Wall and
/// Zero Gamma with the same formula, and converts NDX levels to NQ prices with the
/// same live offset the website applies. Refreshes itself while the chart is open.
/// </summary>
[DisplayName("GEX Levels (gexterm)")]
[Category(IndicatorCategories.ClustersProfilesLevels)]
[Description("Proyecta Call Wall, Put Wall y Zero Gamma de gexterm.duckdns.org en el gráfico, con actualización automática.")]
public class GexLevelsIndicator : Indicator
{
	private static readonly TimeSpan UiTimerInterval = TimeSpan.FromSeconds(1);

	// Two GEX levels closer than 0.15% of the price would draw as one thick line.
	private const double MinLevelGapShare = 0.0015d;

	private static readonly Color DefaultCallWall = Color.FromArgb(255, 95, 211, 95);
	private static readonly Color DefaultPutWall = Color.FromArgb(255, 229, 56, 59);
	private static readonly Color DefaultCallWallOi = Color.FromArgb(255, 82, 220, 106);
	private static readonly Color DefaultPutWallOi = Color.FromArgb(255, 237, 59, 59);
	private static readonly Color DefaultZeroGamma = Color.FromArgb(255, 240, 176, 50);
	private static readonly Color DefaultPositiveGex = Color.FromArgb(255, 95, 211, 95);
	private static readonly Color DefaultNegativeGex = Color.FromArgb(255, 229, 56, 59);
	private static readonly Color LabelText = Color.FromArgb(255, 11, 13, 17);
	private static readonly Color PanelBack = Color.FromArgb(220, 11, 11, 13);
	private static readonly Color PanelBorder = Color.FromArgb(255, 38, 38, 44);
	private static readonly Color PanelText = Color.FromArgb(255, 232, 232, 236);
	private static readonly Color PanelMuted = Color.FromArgb(255, 139, 139, 150);
	private static readonly Color StatusOk = Color.FromArgb(255, 95, 211, 95);
	private static readonly Color StatusStale = Color.FromArgb(255, 240, 160, 48);
	private static readonly Color StatusBad = Color.FromArgb(255, 229, 56, 59);

	private readonly object _loopLock = new();
	private readonly object _pickLock = new();
	private readonly GexClient _client = new();
	private readonly List<LabelItem> _leftLabels = new();
	private readonly List<LabelItem> _rightLabels = new();
	private int _lastPriceY = int.MinValue;
	private volatile IReadOnlyList<GexLevelPick> _picks = Array.Empty<GexLevelPick>();
	private volatile IReadOnlyList<GexProfileBar> _profile = Array.Empty<GexProfileBar>();

	private GexWeight _weight = GexWeight.Volume;
	private int _profileOffsetBars = 3;
	private int _profileMaxBarWidth = 320;
	private int _profileBarThickness = 2;
	private int _profileOpacity = 65;
	private Color _profilePositiveColor = DefaultPositiveGex;
	private Color _profileNegativeColor = DefaultNegativeGex;
	private Color _profileAxisColor = Color.FromArgb(255, 120, 120, 130);
	private RenderPen? _profileAxisPen;
	private Color _profileAxisPenColor = Color.Empty;

	private Color _callWallColor = DefaultCallWall;
	private Color _putWallColor = DefaultPutWall;
	private Color _callWallOiColor = DefaultCallWallOi;
	private Color _putWallOiColor = DefaultPutWallOi;
	private Color _zeroGammaColor = DefaultZeroGamma;
	private Color _positiveGexColor = DefaultPositiveGex;
	private Color _negativeGexColor = DefaultNegativeGex;
	private int _topLevelsCount = 3;
	private int _topLevelsMinPercent = 25;

	private CancellationTokenSource? _cts;
	private Task? _pollTask;

	private volatile GexState? _state;
	private volatile string? _lastError;
	private long _lastSuccessTicks;
	private int _dirty;
	private bool _wasStale;

	private RenderFont _font = new("Segoe UI", 8f);
	private RenderFont _smallFont = new("Segoe UI", 7f);
	private float _fontSize = 8f;
	private RenderPen? _panelBorderPen;

	public GexLevelsIndicator()
	{
		// Overlay: hide the default series and never let the indicator move to its
		// own panel, where PriceChartContainer is null and nothing is drawn.
		((ValueDataSeries)DataSeries[0]).VisualType = VisualMode.Hide;
		DataSeries[0].IsHidden = true;

		DenyToChangePanel = true;
		EnableCustomDrawing = true;
		SubscribeToDrawingEvents(DrawingLayouts.Historical | DrawingLayouts.LatestBar | DrawingLayouts.Final);
	}

	// ------------------------------------------------------------------ settings

	[Display(Name = "Símbolo en la web", GroupName = "Datos", Description = "Ticker que se consulta en gexterm.duckdns.org. NDX produce los niveles que la web proyecta a NQ.", Order = 10)]
	public string SourceSymbol { get; set; } = "NDX";

	[Display(Name = "Proyectar NDX→NQ", GroupName = "Datos", Description = "En gráficos NQ/MNQ suma a cada nivel la misma diferencia NQ − NDX que usa la web.", Order = 20)]
	public bool ProjectToFutures { get; set; } = true;

	[Display(Name = "Base del GEX", GroupName = "Datos", Order = 30)]
	public GexWeight Weight
	{
		get => _weight;
		set
		{
			if (value == _weight)
				return;

			_weight = value;
			Repick();
			RedrawChartSafe();
		}
	}

	[Display(Name = "Vencimiento", GroupName = "Datos", Order = 40)]
	public GexScope Scope { get; set; } = GexScope.Latest;

	[Display(Name = "Actualizar cada (seg)", GroupName = "Datos", Description = "Cada cuántos segundos se consulta la web. La web recibe datos nuevos cada minuto.", Order = 50)]
	[Range(5, 300)]
	public int RefreshSeconds { get; set; } = 15;

	[Display(Name = "Muros Call / Put", GroupName = "Niveles", Order = 10)]
	public bool ShowWalls { get; set; } = true;

	[Display(Name = "Muros OI", GroupName = "Niveles", Description = "Muestra también Call Wall y Put Wall calculados con interés abierto (lado derecho), como la web.", Order = 20)]
	public bool DrawOiWalls { get; set; } = true;

	[Display(Name = "Zero Gamma", GroupName = "Niveles", Order = 30)]
	public bool ShowZeroGamma { get; set; } = true;

	[Display(Name = "Niveles GEX principales", GroupName = "Niveles", Description = "Los strikes con más GEX: verde si es positivo (techo) y rojo si es negativo (suelo). Son las barras de la web.", Order = 40)]
	public bool ShowTopLevels { get; set; } = true;

	[Display(Name = "Cuántos niveles GEX", GroupName = "Niveles", Description = "Cantidad máxima de niveles GEX principales.", Order = 50)]
	[Range(1, GexLevelPicker.MaxLevels)]
	public int TopLevelsCount
	{
		get => _topLevelsCount;
		set
		{
			var count = Math.Clamp(value, 1, GexLevelPicker.MaxLevels);

			if (count == _topLevelsCount)
				return;

			_topLevelsCount = count;
			Repick();
			RedrawChartSafe();
		}
	}

	[Display(Name = "Fuerza mínima (%)", GroupName = "Niveles", Description = "Un nivel entra solo si su GEX llega a este porcentaje del mayor del momento. Un nivel que ya está en pantalla se queda hasta bajar un 20% de ese corte, así no salta cada minuto.", Order = 60)]
	[Range(1, 100)]
	public int TopLevelsMinPercent
	{
		get => _topLevelsMinPercent;
		set
		{
			var percent = Math.Clamp(value, 1, 100);

			if (percent == _topLevelsMinPercent)
				return;

			_topLevelsMinPercent = percent;
			Repick();
			RedrawChartSafe();
		}
	}

	[Display(Name = "Call Wall · VOL", GroupName = "Colores", Order = 10)]
	public Color CallWallColor
	{
		get => _callWallColor;
		set
		{
			_callWallColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Put Wall · VOL", GroupName = "Colores", Order = 20)]
	public Color PutWallColor
	{
		get => _putWallColor;
		set
		{
			_putWallColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Call Wall · OI", GroupName = "Colores", Order = 30)]
	public Color CallWallOiColor
	{
		get => _callWallOiColor;
		set
		{
			_callWallOiColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Put Wall · OI", GroupName = "Colores", Order = 40)]
	public Color PutWallOiColor
	{
		get => _putWallOiColor;
		set
		{
			_putWallOiColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Zero Gamma", GroupName = "Colores", Order = 50)]
	public Color ZeroGammaColor
	{
		get => _zeroGammaColor;
		set
		{
			_zeroGammaColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "GEX positivo", GroupName = "Colores", Order = 60)]
	public Color PositiveGexColor
	{
		get => _positiveGexColor;
		set
		{
			_positiveGexColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "GEX negativo", GroupName = "Colores", Order = 70)]
	public Color NegativeGexColor
	{
		get => _negativeGexColor;
		set
		{
			_negativeGexColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Perfil GEX (histograma)", GroupName = "Perfil", Description = "Perfil divergente por strike, como un Options Profile: verde a la derecha (gamma positiva) y rojo a la izquierda (gamma negativa).", Order = 10)]
	public bool ShowProfile { get; set; } = true;

	[Display(Name = "Distancia al gráfico (velas)", GroupName = "Perfil", Description = "Separación del eje vertical respecto a la última vela, en velas.", Order = 20)]
	[Range(0, 200)]
	public int ProfileOffsetBars
	{
		get => _profileOffsetBars;
		set
		{
			var bars = Math.Clamp(value, 0, 200);

			if (bars == _profileOffsetBars)
				return;

			_profileOffsetBars = bars;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Ancho máximo (px)", GroupName = "Perfil", Description = "Ancho de la barra más grande. Las demás se escalan respecto a ella y no cambian con el zoom.", Order = 30)]
	[Range(20, 400)]
	public int ProfileBarWidth
	{
		get => _profileMaxBarWidth;
		set
		{
			var width = Math.Clamp(value, 20, 400);

			if (width == _profileMaxBarWidth)
				return;

			_profileMaxBarWidth = width;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Grosor de barra (px)", GroupName = "Perfil", Order = 40)]
	[Range(1, 10)]
	public int ProfileBarThickness
	{
		get => _profileBarThickness;
		set
		{
			var thickness = Math.Clamp(value, 1, 10);

			if (thickness == _profileBarThickness)
				return;

			_profileBarThickness = thickness;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Opacidad (%)", GroupName = "Perfil", Description = "Transparencia de las barras y del eje sobre el fondo del gráfico.", Order = 50)]
	[Range(5, 100)]
	public int ProfileOpacity
	{
		get => _profileOpacity;
		set
		{
			var opacity = Math.Clamp(value, 5, 100);

			if (opacity == _profileOpacity)
				return;

			_profileOpacity = opacity;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Perfil positivo (calls)", GroupName = "Perfil", Order = 60)]
	public Color ProfilePositiveColor
	{
		get => _profilePositiveColor;
		set
		{
			_profilePositiveColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Perfil negativo (puts)", GroupName = "Perfil", Order = 70)]
	public Color ProfileNegativeColor
	{
		get => _profileNegativeColor;
		set
		{
			_profileNegativeColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Eje del perfil", GroupName = "Perfil", Order = 80)]
	public Color ProfileAxisColor
	{
		get => _profileAxisColor;
		set
		{
			_profileAxisColor = value;
			RedrawChartSafe();
		}
	}

	[Display(Name = "Mostrar estado", GroupName = "Visual", Description = "Panel con la hora del último dato y aviso si falla la conexión.", Order = 10)]
	public bool ShowStatus { get; set; } = true;

	[Display(Name = "Tamaño de etiquetas", GroupName = "Visual", Order = 20)]
	[Range(6, 20)]
	public float LabelFontSize
	{
		get => _fontSize;
		set
		{
			var size = Math.Clamp(value, 6f, 20f);

			if (Math.Abs(size - _fontSize) < 0.01f)
				return;

			_fontSize = size;
			_font = new RenderFont("Segoe UI", size);
			_smallFont = new RenderFont("Segoe UI", Math.Max(6f, size - 1f));
			RedrawChartSafe();
		}
	}

	// ------------------------------------------------------------------ lifecycle

	protected override void OnInitialize()
	{
		lock (_loopLock)
		{
			StopLoop();
			_state = null;
			_lastError = null;
			_lastSuccessTicks = 0;
			_wasStale = false;
			_picks = Array.Empty<GexLevelPick>();
			_profile = Array.Empty<GexProfileBar>();
			_cts = new CancellationTokenSource();
			var token = _cts.Token;
			_pollTask = Task.Run(() => PollLoopAsync(token), token);
		}

		SubscribeToTimer(UiTimerInterval, OnUiTimer);
	}

	protected override void OnDispose()
	{
		try
		{
			UnsubscribeFromTimer(UiTimerInterval, OnUiTimer);
		}
		catch
		{
			// ignored: the chart may already be closed
		}

		lock (_loopLock)
			StopLoop();

		_client.Dispose();
		base.OnDispose();
	}

	protected override void OnCalculate(int bar, decimal value)
	{
		// Overlay only: levels do not depend on chart bars.
	}

	private void StopLoop()
	{
		try
		{
			_cts?.Cancel();
			_cts?.Dispose();
		}
		catch
		{
			// ignored
		}

		_cts = null;
		_pollTask = null;
	}

	private void OnUiTimer()
	{
		if (Interlocked.Exchange(ref _dirty, 0) == 1)
		{
			RedrawChartSafe();
			return;
		}

		// Repaint when the data crosses the stale line, so the warning appears
		// even if the market is quiet and no new ticks redraw the chart.
		var stale = IsStateStale(_state);

		if (stale != _wasStale)
		{
			_wasStale = stale;
			RedrawChartSafe();
		}
	}

	private static bool IsStateStale(GexState? state) =>
		state is not null &&
		GexStatus.IsDataStale(DataAsOf(state), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

	// Timestamp the website sent for the snapshot. Zero means the website did not
	// say when the data is from, so it cannot pass as fresh.
	private static long DataAsOf(GexState state)
	{
		if (state.DataAsOf > 0)
			return state.DataAsOf;

		if (state.Volume.AsOf > 0)
			return state.Volume.AsOf;

		return state.Oi.AsOf;
	}

	// Rebuild the significant GEX levels from the stored snapshot, keeping the
	// previous selection so the list does not jump on small changes.
	private void Repick()
	{
		var state = _state;

		if (state is null)
		{
			_picks = Array.Empty<GexLevelPick>();
			_profile = Array.Empty<GexProfileBar>();
			return;
		}

		var result = Weight == GexWeight.Volume ? state.Volume : state.Oi;

		lock (_pickLock)
		{
			_picks = GexLevelPicker.Pick(
				result.Distribution,
				Weight == GexWeight.Volume,
				TopLevelsCount,
				TopLevelsMinPercent / 100d,
				_picks,
				MinLevelGapShare);

			// Normalized once per snapshot: the render only maps prices to pixels.
			_profile = GexProfile.Build(result.Distribution, Weight == GexWeight.Volume);
		}
	}

	private void RedrawChartSafe()
	{
		try
		{
			RedrawChart();
		}
		catch
		{
			// ignored: render is retried on the next tick or timer
		}
	}

	// ------------------------------------------------------------------ data feed

	private async Task PollLoopAsync(CancellationToken token)
	{
		long lastAsOf = 0;

		while (!token.IsCancellationRequested)
		{
			try
			{
				var symbol = string.IsNullOrWhiteSpace(SourceSymbol) ? "NDX" : SourceSymbol.Trim();
				var response = await _client.FetchChartAsync(symbol, lastAsOf, token).ConfigureAwait(false);
				var chart = response?.Chart;

				if (chart is null || chart.Rows is null || chart.Rows.Count == 0 || !(chart.Spot > 0))
					throw new InvalidOperationException("La web no devolvió datos.");

				if (_state is null || chart.AsOf != lastAsOf)
				{
					var volume = GexCalculator.Compute(chart, Scope, GexWeight.Volume);
					var oi = GexCalculator.Compute(chart, Scope, GexWeight.OpenInterest);

					if (volume.Strikes == 0 && oi.Strikes == 0)
					{
						_lastError = "Sin contratos para ese vencimiento.";
					}
					else
					{
						var spot = chart.Spot ?? 0d;
						var future = chart.Futures?.Price;

						_state = new GexState
						{
							DataAsOf = chart.AsOf,
							Volume = volume,
							Oi = oi,
							Spot = spot,
							FuturePrice = future,
							Basis = future is > 0d ? future.Value - spot : 0d,
							FutureSymbol = chart.Futures?.Symbol,
							SourceSymbol = string.IsNullOrWhiteSpace(chart.Symbol) ? symbol : chart.Symbol!
						};
						_lastError = null;
						Interlocked.Exchange(ref _lastSuccessTicks, DateTime.UtcNow.Ticks);
						Repick();
					}

					if (chart.AsOf > lastAsOf)
						lastAsOf = chart.AsOf;

					Interlocked.Exchange(ref _dirty, 1);
				}
				else
				{
					_lastError = null;
					Interlocked.Exchange(ref _lastSuccessTicks, DateTime.UtcNow.Ticks);
				}
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				break;
			}
			catch (Exception ex)
			{
				_lastError = ShortError(ex);
				Interlocked.Exchange(ref _dirty, 1);
			}

			var interval = Math.Clamp(RefreshSeconds, 5, 300);

			try
			{
				await Task.Delay(TimeSpan.FromSeconds(interval), token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				break;
			}
		}
	}

	private static string ShortError(Exception ex)
	{
		var message = ex.Message;

		if (ex is TaskCanceledException || ex is TimeoutException || ex is HttpRequestException)
			return "Sin conexión con la web";

		return string.IsNullOrWhiteSpace(message) ? "Error de consulta" : message;
	}

	// ------------------------------------------------------------------ rendering

	protected override void OnRender(RenderContext context, DrawingLayouts layout)
	{
		var chart = ChartInfo;
		var container = chart?.PriceChartContainer;

		if (chart is null || container is null)
			return;

		// Anchor to the price panel itself, not to the first bar: with few bars the
		// chart is mostly empty and the levels must still span the panel.
		var region = container.Region;
		var plotLeft = Math.Clamp(region.Left + 2, 0, context.Size.Width);
		var plotRight = Math.Clamp(region.Right - 2, 0, context.Size.Width);
		var plotTop = Math.Max(0, region.Top);
		var plotBottom = Math.Min(context.Size.Height, region.Bottom);

		if (plotRight - plotLeft < 40 || plotBottom - plotTop < 40)
			return;

		var state = _state;
		var instrument = (InstrumentInfo?.Instrument ?? string.Empty).ToUpperInvariant();
		var isNq = instrument.Contains("NQ", StringComparison.Ordinal);
		var isNdx = instrument.Contains("NDX", StringComparison.Ordinal);
		var project = ProjectToFutures && isNq;
		var offset = project ? state?.Basis ?? 0d : 0d;
		var compatible = isNq || isNdx;

		if (ShowStatus)
			DrawStatus(context, state, plotLeft, plotBottom, instrument, isNq, isNdx, project);

		// Y of the last close: the chart's own price tag covers that row on the
		// right, so a label there is shifted left to stay readable.
		_lastPriceY = int.MinValue;

		// CurrentBar is one ahead of the last bar index, so clamp it. Comparing it
		// against TotalBars directly skipped the last candle and the profile.
		var lastIndex = Math.Min(CurrentBar - 1, container.TotalBars - 1);

		if (lastIndex >= 0)
		{
			var lastCandle = GetCandle(lastIndex);

			if (lastCandle is not null)
				_lastPriceY = chart.GetYByPrice(lastCandle.Close, false);
		}

		if (state is null || !compatible)
			return;

		var primary = Weight == GexWeight.Volume ? state.Volume : state.Oi;
		var secondary = Weight == GexWeight.Volume ? state.Oi : state.Volume;

		if (primary.Strikes == 0)
			return;

		var scopeSuffix = primary.Scope == GexScope.ZeroDte ? " · 0DTE" : string.Empty;
		_leftLabels.Clear();
		_rightLabels.Clear();

		if (Weight == GexWeight.Volume)
		{
			if (ShowWalls)
			{
				AddLabel(_leftLabels, "Call Wall · VOL" + scopeSuffix, primary.CallWall, offset, CallWallColor, true, true);
				AddLabel(_leftLabels, "Put Wall · VOL" + scopeSuffix, primary.PutWall, offset, PutWallColor, true, true);
			}

			if (ShowZeroGamma)
				AddLabel(_rightLabels, "Zero Gamma · VOL", primary.ZeroGamma, offset, ZeroGammaColor, true, true);

			if (DrawOiWalls && secondary.Strikes > 0)
			{
				AddLabel(_rightLabels, "Call Wall · OI" + scopeSuffix, secondary.CallWall, offset, CallWallOiColor, true, true);
				AddLabel(_rightLabels, "Put Wall · OI" + scopeSuffix, secondary.PutWall, offset, PutWallOiColor, true, true);
			}
		}
		else
		{
			if (ShowWalls)
			{
				AddLabel(_rightLabels, "Call Wall · OI" + scopeSuffix, primary.CallWall, offset, CallWallOiColor, true, true);
				AddLabel(_rightLabels, "Put Wall · OI" + scopeSuffix, primary.PutWall, offset, PutWallOiColor, true, true);
			}

			if (ShowZeroGamma)
				AddLabel(_rightLabels, "Zero Gamma · OI", primary.ZeroGamma, offset, ZeroGammaColor, true, true);
		}

		// Same idea as the website bars: the biggest positive GEX strikes in green,
		// the biggest negative ones in red. A strike already drawn as a wall is skipped.
		if (ShowTopLevels)
		{
			foreach (var pick in _picks)
			{
				if (!double.IsFinite(pick.Strike))
					continue;

				if (IsAlreadyDrawn(pick.Strike + offset))
					continue;

				var magnitude = Math.Abs(pick.Value) / 1_000_000d;
				var name = (pick.IsPositive ? "GEX+ " : "GEX- ") + magnitude.ToString("0", CultureInfo.InvariantCulture) + " $MM";

				AddLabel(
					pick.IsPositive ? _leftLabels : _rightLabels,
					name,
					pick.Strike,
					offset,
					pick.IsPositive ? PositiveGexColor : NegativeGexColor,
					true,
					true);
			}
		}

		// The histogram is drawn before the level lines, so Call Wall, Put Wall and
		// Zero Gamma stay on top and are never hidden by a bar.
		var profileBars = _profile;

		if (ShowProfile && profileBars.Count > 0)
		{
			if (TryGetProfileLayout(chart, container.TotalBars, plotLeft, plotRight, out var axisX, out var barLimit))
				DrawProfile(context, chart, profileBars, offset, axisX, barLimit, plotTop, plotBottom);
		}

		DrawLevelGroup(context, chart, _leftLabels, plotLeft, plotRight, plotTop, plotBottom, true);
		DrawLevelGroup(context, chart, _rightLabels, plotLeft, plotRight, plotTop, plotBottom, false);
	}

	// Axis X and shared bar scale. The axis starts a configurable distance to the
	// right of the last candle, then shifts so both sides keep the full configured
	// width: zoom changes the bar spacing, never the bar lengths. Returns false when
	// the last candle is not on screen, so an old profile never shows at the edge.
	private bool TryGetProfileLayout(IChart chart, int totalBars, int plotLeft, int plotRight, out int axisX, out int barLimit)
	{
		axisX = int.MinValue;
		barLimit = 0;

		// CurrentBar is one ahead of the last bar index, so clamp it instead of
		// rejecting it when it equals TotalBars.
		var lastBar = Math.Min(CurrentBar - 1, totalBars - 1);

		if (lastBar < 0 || totalBars <= 0)
			return false;

		var lastX = chart.GetXByBar(lastBar, false);

		if (lastX < plotLeft || lastX > plotRight)
			return false;

		var spacing = 10;

		if (lastBar > 0)
		{
			var previousX = chart.GetXByBar(lastBar - 1, false);

			if (previousX > 0 && lastX > previousX && lastX - previousX <= 60)
				spacing = lastX - previousX;
		}

		var desired = lastX + spacing * Math.Clamp(_profileOffsetBars, 0, 200);
		var maxWidth = Math.Clamp(_profileMaxBarWidth, 20, 400);
		var minAxis = plotLeft + 2 + maxWidth;
		var maxAxis = plotRight - 2 - maxWidth;

		if (minAxis <= maxAxis)
		{
			barLimit = maxWidth;
			axisX = Math.Clamp(desired, minAxis, maxAxis);
			return true;
		}

		// Narrow panel: center the axis and use the same half width on both sides.
		var half = (plotRight - plotLeft - 4) / 2;

		if (half < 1)
			return false;

		barLimit = Math.Min(maxWidth, half);
		axisX = plotLeft + 2 + half;
		return true;
	}

	// Divergent histogram anchored to the axis: green to the right for positive
	// GEX, red to the left for negative GEX. Both sides use the same pixel scale
	// (share of the largest absolute value times the shared width limit).
	private void DrawProfile(RenderContext context, IChart chart, IReadOnlyList<GexProfileBar> bars, double offset, int axisX, int barLimit, int plotTop, int plotBottom)
	{
		var thickness = Math.Clamp(_profileBarThickness, 1, 10);
		var alpha = (int)Math.Round(Math.Clamp(_profileOpacity, 5, 100) * 255d / 100d);
		var positive = Color.FromArgb(alpha, _profilePositiveColor);
		var negative = Color.FromArgb(alpha, _profileNegativeColor);

		if (barLimit <= 0)
			return;

		foreach (var bar in bars)
		{
			if (!(bar.Share > 0d))
				continue;

			var price = bar.Strike + offset;

			if (!double.IsFinite(price) || !(price > 0d))
				continue;

			var y = chart.GetYByPrice((decimal)price, false);

			// Clip to the visible price range of the panel.
			if (y < plotTop + 1 || y > plotBottom - 1)
				continue;

			var isPositive = bar.Value > 0d;
			// Every strike is drawn: a tiny share keeps a 1 px tick, as on the website.
			var width = Math.Max(1, (int)Math.Round(GexProfile.PixelWidth(bar.Share, barLimit, barLimit)));

			var top = y - thickness / 2;
			var rect = isPositive
				? new System.Drawing.Rectangle(axisX + 1, top, width, thickness)
				: new System.Drawing.Rectangle(axisX - width, top, width, thickness);

			context.FillRectangle(isPositive ? positive : negative, rect);
		}

		// Thin axis line. The pen is rebuilt only when its color changes.
		if (_profileAxisPen is null || _profileAxisPenColor != _profileAxisColor)
		{
			_profileAxisPenColor = _profileAxisColor;
			_profileAxisPen = new RenderPen(Color.FromArgb(110, _profileAxisColor), 1f);
		}

		context.DrawLine(_profileAxisPen, axisX, plotTop + 1, axisX, plotBottom - 1);
	}

	private bool IsAlreadyDrawn(double price)
	{
		foreach (var item in _leftLabels)
		{
			if (Math.Abs(item.Price - price) < 0.01d)
				return true;
		}

		foreach (var item in _rightLabels)
		{
			if (Math.Abs(item.Price - price) < 0.01d)
				return true;
		}

		return false;
	}

	private void AddLabel(List<LabelItem> list, string name, double? rawPrice, double offset, Color color, bool dotted, bool visible)
	{
		if (!visible || rawPrice is not double raw || !(raw > 0d) || !double.IsFinite(raw))
			return;

		var price = raw + offset;

		if (!double.IsFinite(price))
			return;

		list.Add(new LabelItem(name, price, color, dotted));
	}

	private void DrawLevelGroup(RenderContext context, IChart chart, List<LabelItem> items, int plotLeft, int plotRight, int plotTop, int plotBottom, bool leftSide)
	{
		if (items.Count == 0)
			return;

		// Measure first and drop labels outside the visible price range.
		var placed = new List<PlacedLabel>();

		foreach (var item in items)
		{
			var y = chart.GetYByPrice((decimal)item.Price, false);

			if (y <= plotTop + 2 || y >= plotBottom - 2)
				continue;

			var text = item.Name + " " + item.Price.ToString("0.00", CultureInfo.InvariantCulture);
			var textSize = context.MeasureString(text, _font);

			if (textSize.Width <= 0 || textSize.Height <= 0)
				continue;

			placed.Add(new PlacedLabel(item, y, text, textSize.Width + 18, textSize.Height + 8));
		}

		if (placed.Count == 0)
			return;

		// Draw the level lines across the plot first.
		foreach (var label in placed)
			DrawLevelLine(context, label.RealY, plotLeft, plotRight, label.Item.Color, label.Item.Dotted);

		// Same separation rule as the website: sort by height and push labels apart,
		// with a short leader line when a label must move away from its level.
		placed.Sort((a, b) => a.RealY.CompareTo(b.RealY));
		var tops = new int[placed.Count];
		var cursor = plotTop + 4;

		for (var i = 0; i < placed.Count; i++)
		{
			var centerTop = placed[i].RealY - placed[i].Height / 2;
			tops[i] = Math.Max(centerTop, cursor);
			cursor = tops[i] + placed[i].Height + 3;
		}

		var overflow = cursor - (plotBottom - 4);

		if (overflow > 0)
		{
			for (var i = placed.Count - 1; i >= 0; i--)
			{
				var maxTop = (i == placed.Count - 1 ? plotBottom - 4 : tops[i + 1] - 3) - placed[i].Height;

				if (tops[i] > maxTop)
					tops[i] = maxTop;

				if (tops[i] < plotTop + 4)
					tops[i] = plotTop + 4;
			}
		}

		for (var i = 0; i < placed.Count; i++)
		{
			var label = placed[i];
			var top = tops[i];
			var boxWidth = label.Width;
			var x = leftSide ? plotLeft + 10 : plotRight - 10 - boxWidth;

			if (!leftSide && _lastPriceY != int.MinValue && Math.Abs(top + label.Height / 2 - _lastPriceY) < 26)
				x -= 130;

			if (x < 0 || x + boxWidth > context.Size.Width)
				continue;

			var rect = new System.Drawing.Rectangle(x, top, boxWidth, label.Height);

			// Leader line from the box edge to the real level.
			if (Math.Abs(top + label.Height / 2 - label.RealY) > 1)
			{
				var penColor = Color.FromArgb(150, label.Item.Color);
				var pen = new RenderPen(penColor, 1f);
				var edgeX = leftSide ? x : x + boxWidth;
				var anchorX = leftSide ? edgeX - 7 : edgeX + 7;
				context.DrawLine(pen, anchorX, label.RealY, edgeX, top + label.Height / 2);
			}

			context.FillRectangle(label.Item.Color, rect);
			context.DrawString(label.Text, _font, LabelText, rect.X + 7, rect.Y + 3);
		}
	}

	private static void DrawLevelLine(RenderContext context, int y, int x1, int x2, Color color, bool dotted)
	{
		if (x2 <= x1)
			return;

		var lineColor = dotted ? Color.FromArgb(235, color) : Color.FromArgb(200, color);
		var pen = new RenderPen(lineColor, 1.5f);
		var dash = dotted ? 1 : 8;
		var gap = dotted ? 3 : 4;
		var step = dash + gap;

		for (var x = x1; x < x2; x += step)
		{
			var end = Math.Min(x + dash, x2);
			context.DrawLine(pen, x, y, end, y);
		}
	}

	private void DrawStatus(RenderContext context, GexState? state, int plotLeft, int plotBottom, string instrument, bool isNq, bool isNdx, bool project)
	{
		var error = _lastError;
		var lastSuccess = Interlocked.Read(ref _lastSuccessTicks);
		var secondsSinceSuccess = lastSuccess == 0 ? double.MaxValue : (DateTime.UtcNow - new DateTime(lastSuccess, DateTimeKind.Utc)).TotalSeconds;
		var staleAfter = Math.Clamp(RefreshSeconds, 5, 300) * 3.0;

		var result = state is null ? null : Weight == GexWeight.Volume ? state.Volume : state.Oi;
		var scopeName = result is null
			? "latest"
			: result.Scope switch
			{
				GexScope.ZeroDte => "0DTE",
				GexScope.Next => "next",
				GexScope.Aggregate90d => "90d",
				_ => "latest"
			};
		var expiry = result is null ? string.Empty : FormatMmDd(result.Expiry);
		var weightName = Weight == GexWeight.Volume ? "VOL" : "OI";
		var route = state is null
			? string.Empty
			: project ? state.SourceSymbol + "→" + (state.FutureSymbol ?? "NQ") : state.SourceSymbol;
		var time = result is null ? string.Empty : GexCalculator.EtTime(result.AsOf).ToString("h:mm:ss tt", CultureInfo.InvariantCulture);
		var spotText = state is null
			? string.Empty
			: (project && state.FuturePrice is double f ? f : state.Spot).ToString("N2", CultureInfo.InvariantCulture);
		var dataAsOf = state is null ? 0L : DataAsOf(state);

		var status = GexStatus.Evaluate(
			isNq || isNdx,
			isNq,
			state is not null,
			error,
			route,
			scopeName,
			expiry,
			weightName,
			dataAsOf,
			time,
			spotText,
			secondsSinceSuccess,
			staleAfter,
			DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

		var line1 = status.Line1;
		var line2 = status.Line2;
		var dot = status.Tone switch
		{
			GexStatusTone.Ok => StatusOk,
			GexStatusTone.Bad => StatusBad,
			_ => StatusStale
		};

		var width1 = context.MeasureString(line1, _font);
		var width2 = context.MeasureString(line2, _smallFont);
		var width = Math.Max(width1.Width, width2.Width) + 30;
		var height = width1.Height + width2.Height + 12;
		var x = Math.Min(plotLeft + 8, Math.Max(4, context.Size.Width - width - 4));

		// Bottom-left corner: the top-left belongs to the chart legend (OHLC).
		var y = Math.Max(4, plotBottom - height - 10);
		var rect = new System.Drawing.Rectangle(x, y, width, height);

		context.FillRectangle(PanelBack, rect);

		_panelBorderPen ??= new RenderPen(PanelBorder, 1f);
		context.DrawRectangle(_panelBorderPen, rect);
		context.FillEllipse(dot, new System.Drawing.Rectangle(x + 8, y + 8, 7, 7));
		context.DrawString(line1, _font, PanelText, x + 20, y + 5);
		context.DrawString(line2, _smallFont, error is null ? PanelMuted : StatusStale, x + 20, y + 6 + width1.Height);
	}

	private static string FormatMmDd(string? expiry)
	{
		if (string.IsNullOrEmpty(expiry))
			return string.Empty;

		return expiry.Length >= 10 ? expiry.Substring(5, 2) + "/" + expiry.Substring(8, 2) : expiry;
	}

	// ------------------------------------------------------------------ nested types

	private sealed class GexState
	{
		public long DataAsOf { get; init; }
		public GexResult Volume { get; init; } = new();
		public GexResult Oi { get; init; } = new();
		public double Spot { get; init; }
		public double? FuturePrice { get; init; }
		public double Basis { get; init; }
		public string? FutureSymbol { get; init; }
		public string SourceSymbol { get; init; } = "NDX";
	}

	private sealed class LabelItem
	{
		public LabelItem(string name, double price, Color color, bool dotted)
		{
			Name = name;
			Price = price;
			Color = color;
			Dotted = dotted;
		}

		public string Name { get; }
		public double Price { get; }
		public Color Color { get; }
		public bool Dotted { get; }
	}

	private sealed class PlacedLabel
	{
		public PlacedLabel(LabelItem item, int realY, string text, int width, int height)
		{
			Item = item;
			RealY = realY;
			Text = text;
			Width = width;
			Height = height;
		}

		public LabelItem Item { get; }
		public int RealY { get; }
		public string Text { get; }
		public int Width { get; }
		public int Height { get; }
	}
}
