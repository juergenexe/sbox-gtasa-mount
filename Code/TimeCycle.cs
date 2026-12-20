using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// San Andreas' clock and weather, driven by the game's own timecyc.dat: one in-game minute passes each real
/// second, like the game, and the sun, moon, sky, ambient light and fog follow the time and the weather.
/// Each region (Los Santos, San Fierro, Las Venturas, the countryside, the desert) has its own weathers,
/// and a new one blends in every few hours. Objects the game only shows at certain hours (lit windows at
/// night, ...) are switched with the clock.
///
/// Console: gtasa_time &lt;hour&gt;, gtasa_weather &lt;name or number&gt;, gtasa_timescale &lt;minutes per second&gt;.
/// </summary>
[Title( "GTA Time Cycle" ), Category( "GTA San Andreas" ), Icon( "schedule" )]
public sealed class GtaTimeCycle : Component
{
	/// <summary>The hour of day, 0 to 24.</summary>
	[Property, Sync( SyncFlags.FromHost ), Range( 0, 24 )] public float Hour { get; set; } = 12;
	/// <summary>The weather being blended in, as its place in timecyc.dat.</summary>
	[Property, Sync( SyncFlags.FromHost )] public int Weather { get; set; } = 0;
	/// <summary>The weather being blended out.</summary>
	[Property, Sync( SyncFlags.FromHost )] public int PreviousWeather { get; set; } = 0;
	/// <summary>How far the change from <see cref="PreviousWeather"/> to <see cref="Weather"/> has got, 0 to 1.</summary>
	[Property, Sync( SyncFlags.FromHost )] public float WeatherBlend { get; set; } = 1;
	/// <summary>Leave the weather alone instead of letting it change by itself.</summary>
	[Property, Sync( SyncFlags.FromHost )] public bool WeatherLocked { get; set; }

	[ConVar( "gtasa_timescale", Help = "In-game minutes that pass each real second (1 in GTA, 0 stops the clock)" )]
	public static float MinutesPerSecond { get; set; } = 1;

	/// <summary>The weathers from timecyc.dat, read from the mount when the scene starts.</summary>
	internal List<TimeCycFile.Weather> Weathers { get; set; } = new();

	public static GtaTimeCycle Current { get; private set; }

	/// <summary>The blended look of the moment, for the colour filter and anything else that wants it.</summary>
	public TimeCycFile.Keyframe Now { get; private set; }

	/// <summary>0 at night, 1 in daylight, blended through dawn and dusk (street lights, headlights, ...).</summary>
	public float Daylight { get; private set; } = 1;

	/// <summary>Auto exposure would undo the night; GTA's nights stay dark. Restored when the map goes.</summary>
	const float MaxExposure = 1.4f;
	Tonemapping _tonemapping;
	float _savedMaxExposure;

	// Properties, so they survive the map scene being saved and loaded again after it's built.
	[Property] public DirectionalLight Sun { get; set; }
	[Property] public AmbientLight Ambient { get; set; }
	[Property] public SkyBox2D Sky { get; set; }
	[Property] public Fog Fog { get; set; }
	[Property] public ColorGrading Filter { get; set; }

	/// <summary>
	/// How strongly GTA's colour filter tints the picture (the warm LA haze, the blue nights, the PS2 look).
	/// 0 turns it off; 1 is as strong as the game's own.
	/// </summary>
	[ConVar( "gtasa_colourfilter", Help = "Strength of San Andreas' colour filter, 0 (off) to 1 (like the game)" )]
	public static float FilterStrength { get; set; } = 0.5f;

	float _filterKey = -1;

	const float WeatherChangeHours = 1f;
	float _nextWeatherHour = 15;
	List<GtaTimedObject> _timed;
	int _lastTimedMinute = -1;

	/// <summary>Weathers each region picks from, most likely first. Numbers are places in timecyc.dat.</summary>
	static readonly Dictionary<string, int[]> RegionWeathers = new()
	{
		["la"] = [0, 1, 0, 1, 2, 3, 4],
		["sf"] = [5, 6, 5, 7, 9, 8],
		["vegas"] = [10, 11, 11, 10, 12],
		["country"] = [13, 14, 13, 15, 16],
		["desert"] = [17, 18, 17, 18, 19],
	};

	protected override void OnEnabled()
	{
		Current = this;
		if ( Weathers.Count == 0 && Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) is GtaSaMount mount )
			Weathers = mount.TimeCycle;
	}

	protected override void OnDisabled()
	{
		if ( Current == this ) Current = null;
		RestoreExposure();
	}

	void LimitExposure()
	{
		var tonemapping = Scene.Camera?.GetComponent<Tonemapping>();
		if ( tonemapping == _tonemapping ) return;
		RestoreExposure();
		if ( !tonemapping.IsValid() ) return;
		_tonemapping = tonemapping;
		_savedMaxExposure = tonemapping.MaximumExposure;
		tonemapping.MaximumExposure = MathF.Min( tonemapping.MaximumExposure, MaxExposure );
	}

	void RestoreExposure()
	{
		if ( _tonemapping.IsValid() ) _tonemapping.MaximumExposure = _savedMaxExposure;
		_tonemapping = null;
	}

	protected override void OnUpdate()
	{
		if ( Weathers.Count == 0 ) return;

		if ( !IsProxy )
		{
			var hours = Time.Delta * MinutesPerSecond / 60f;
			Hour = (Hour + hours) % 24;

			if ( WeatherBlend < 1 ) WeatherBlend = MathF.Min( 1, WeatherBlend + hours / WeatherChangeHours );
			if ( !WeatherLocked && MinutesPerSecond > 0 && HoursUntil( _nextWeatherHour ) > 24 - hours * 2 )
			{
				_nextWeatherHour = (Hour + Random.Shared.Float( 3, 6 )) % 24;
				ChangeWeather( PickWeather( RegionAt( ViewPosition() ) ) );
			}
		}

		Now = Sample();
		LimitExposure();
		Apply( Now );
		ApplyFilter( Now );
		UpdateTimedObjects();
	}

	float HoursUntil( float hour ) => ((hour - Hour) % 24 + 24) % 24;

	public void ChangeWeather( int weather, bool instant = false )
	{
		weather = Math.Clamp( weather, 0, Math.Max( 0, Weathers.Count - 1 ) );
		if ( weather == Weather && WeatherBlend >= 1 ) return;
		PreviousWeather = instant ? weather : Weather;
		Weather = weather;
		WeatherBlend = instant ? 1 : 0;
	}

	TimeCycFile.Keyframe Sample()
	{
		var to = Weathers[Math.Clamp( Weather, 0, Weathers.Count - 1 )].At( Hour );
		if ( WeatherBlend >= 1 ) return to;
		var from = Weathers[Math.Clamp( PreviousWeather, 0, Weathers.Count - 1 )].At( Hour );
		return TimeCycFile.Keyframe.Lerp( from, to, WeatherBlend );
	}

	/// <summary>Sun up at 6, down at 20, like the game. The moon takes the other half of the sky.</summary>
	void Apply( in TimeCycFile.Keyframe k )
	{
		var dayT = (Hour - 6f) / 14f;
		var isDay = dayT is >= 0 and <= 1;
		var nightT = (((Hour - 20f) % 24 + 24) % 24) / 10f;
		var t = isDay ? dayT : nightT;

		// East to west across the southern sky. GTA east is s&box -y, north is +x.
		var elevation = MathF.Sin( t * MathF.PI ) * (isDay ? 70f : 50f);
		var across = t * 180f;
		var east = new Vector3( 0, -1, 0 );
		var south = new Vector3( -1, 0, 0 );
		var flat = (east * MathF.Cos( across.DegreeToRadian() ) + south * MathF.Sin( across.DegreeToRadian() ) * 0.6f + Vector3.Up * 0.0001f).Normal;
		var toSun = (flat * MathF.Cos( elevation.DegreeToRadian() ) + Vector3.Up * MathF.Sin( elevation.DegreeToRadian() )).Normal;
		var strength = MathX.Clamp( elevation / 12f, 0, 1 );

		// How much daylight there is: 0 with the sun well below the horizon, 1 once it's properly up.
		var sunHeight = isDay ? elevation : -elevation;
		var daylight = MathX.Clamp( (sunHeight + 6f) / 18f, 0, 1 );
		daylight = daylight * daylight * (3 - 2 * daylight);
		Daylight = daylight;

		if ( Sun.IsValid() )
		{
			Sun.WorldRotation = Rotation.LookAt( -toSun );
			Sun.LightColor = isDay
				? Color.Lerp( k.SunCorona, Color.White, 0.55f ) * (2.4f * strength)
				: new Color( 0.45f, 0.55f, 0.8f ) * (0.22f * strength);
			Sun.SkyColor = Color.Lerp( k.SkyBottom, k.SkyTop, 0.5f ) * 0.5f;
		}

		if ( Ambient.IsValid() )
		{
			var sky = Color.Lerp( k.SkyBottom, k.SkyTop, 0.5f );
			Ambient.Color = ((sky * 0.45f + k.Ambient * 1.5f) * daylight.Remap( 0, 1, 0.25f, 1 )).WithAlpha( 1 );
		}

		if ( Sky.IsValid() )
		{
			// The engine sky is a midday blue: scale it so GTA's own midday sky leaves it alone.
			var sky = Color.Lerp( k.SkyBottom, k.SkyTop, 0.5f );
			var midday = new Color( 0.2f, 0.46f, 0.8f );
			var night = daylight.Remap( 0, 1, 0.12f, 1 );
			Sky.Tint = new Color( MathX.Clamp( sky.r / midday.r, 0, 1.4f ), MathX.Clamp( sky.g / midday.g, 0, 1.4f ), MathX.Clamp( sky.b / midday.b, 0, 1.4f ) ) * night;
		}

		if ( Fog.IsValid() )
		{
			// GTA's fog starts close and its draw distance is short; keep its colour and start, but see further.
			Fog.Color = (k.SkyBottom * daylight.Remap( 0, 1, 0.5f, 1 )).WithAlpha( 1 );
			Fog.StartDistance = MathF.Max( 30, k.FogStart ) * GtaConvert.Scale;
			Fog.DistanceRange = new Vector2( MathF.Max( 30, k.FogStart ) * GtaConvert.Scale, MathF.Max( 400, k.FarClip ) * 2.5f * GtaConvert.Scale );
		}
	}

	/// <summary>
	/// GTA tints the finished picture with two colours from the time cycle (the "colour filter" on PC, much
	/// stronger on the PS2). Here each channel gets a gain from their sum, kept at the same brightness so the
	/// filter changes the colour and not the exposure.
	/// </summary>
	void ApplyFilter( in TimeCycFile.Keyframe k )
	{
		if ( !Filter.IsValid() ) return;

		var strength = MathX.Clamp( FilterStrength, 0, 1 );
		var key = MathF.Round( Hour * 30 ) + Weather * 1000 + MathF.Round( WeatherBlend * 20 ) * 100000 + strength * 7;
		if ( key == _filterKey ) return;
		_filterKey = key;

		var r = k.Filter1.r * k.Filter1.a + k.Filter2.r * k.Filter2.a;
		var g = k.Filter1.g * k.Filter1.a + k.Filter2.g * k.Filter2.a;
		var b = k.Filter1.b * k.Filter1.a + k.Filter2.b * k.Filter2.a;
		var luminance = r * 0.299f + g * 0.587f + b * 0.114f;
		if ( luminance < 0.01f || strength <= 0 )
		{
			Filter.Enabled = false;
			return;
		}

		Filter.Enabled = true;
		Filter.RedCurve = Gain( MathX.Lerp( 1, r / luminance, strength ) );
		Filter.GreenCurve = Gain( MathX.Lerp( 1, g / luminance, strength ) );
		Filter.BlueCurve = Gain( MathX.Lerp( 1, b / luminance, strength ) );
	}

	static Curve Gain( float gain )
	{
		gain = MathX.Clamp( gain, 0.4f, 1.6f );
		// A straight line through 0 with the gain as its slope, flattening out at white.
		// Tangents set to the slope (In counts the other way): frames default to flat ones, which bends the line
		// into an S and crushes the shadows.
		return gain <= 1
			? new Curve( new Curve.Frame( 0, 0, -gain, gain ), new Curve.Frame( 1, gain, -gain, gain ) )
			: new Curve( new Curve.Frame( 0, 0, -gain, gain ), new Curve.Frame( 1 / gain, 1, -gain, 0 ), new Curve.Frame( 1, 1, 0, 0 ) );
	}

	void UpdateTimedObjects()
	{
		var minute = (int)(Hour * 60);
		if ( minute == _lastTimedMinute ) return;
		_lastTimedMinute = minute;

		_timed ??= Scene.GetAllComponents<GtaTimedObject>().ToList();
		var hour = (int)Hour;
		foreach ( var t in _timed )
		{
			if ( !t.IsValid() ) continue;
			var visible = t.On < t.Off ? hour >= t.On && hour < t.Off : hour >= t.On || hour < t.Off;
			foreach ( var r in t.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelf ) )
				if ( r.Enabled != visible ) r.Enabled = visible;
		}
	}

	Vector3 ViewPosition() => Scene.Camera?.WorldPosition ?? WorldPosition;

	/// <summary>Which of the game's weather regions a point is in, roughly as the game draws them.</summary>
	public static string RegionAt( Vector3 position )
	{
		var gx = -position.y / GtaConvert.Scale;
		var gy = position.x / GtaConvert.Scale;
		if ( gx < -1000 && gy > -1200 ) return "sf";
		if ( gx > 800 && gy > 500 ) return "vegas";
		if ( gy > 500 ) return "desert";
		if ( gx > 50 && gy < -800 ) return "la";
		return "country";
	}

	int PickWeather( string region )
	{
		var list = RegionWeathers.TryGetValue( region, out var l ) ? l : RegionWeathers["la"];
		return Random.Shared.FromArray( list );
	}

	public int FindWeather( string name )
	{
		if ( int.TryParse( name, out var index ) ) return index;
		var found = Weathers.FindIndex( w => w.Name.Contains( name, StringComparison.OrdinalIgnoreCase ) );
		return found;
	}

	[ConCmd( "gtasa_time", Help = "Set San Andreas' clock: gtasa_time 21.5" )]
	public static void SetTime( float hour )
	{
		if ( Current is null || Current.IsProxy ) return;
		Current.Hour = ((hour % 24) + 24) % 24;
	}

	[ConCmd( "gtasa_weather", Help = "Set the weather by name or number (gtasa_weather rainy_sf), or 'auto' to let it change by itself" )]
	public static void SetWeather( string name )
	{
		if ( Current is null || Current.IsProxy ) return;
		if ( name.Equals( "auto", StringComparison.OrdinalIgnoreCase ) )
		{
			Current.WeatherLocked = false;
			return;
		}

		var index = Current.FindWeather( name );
		if ( index < 0 || index >= Current.Weathers.Count )
		{
			Log.Info( $"Weathers: {string.Join( ", ", Current.Weathers.Select( ( w, i ) => $"{i} {w.Name.ToLowerInvariant()}" ) )}" );
			return;
		}

		Current.WeatherLocked = true;
		Current.ChangeWeather( index, instant: true );
	}
}

/// <summary>Map objects the game only shows between two hours (lit windows at night, ...).</summary>
[Title( "GTA Timed Object" ), Category( "GTA San Andreas" ), Icon( "nightlight" ), Hide]
public sealed class GtaTimedObject : Component
{
	[Property] public int On { get; set; }
	[Property] public int Off { get; set; }
}
