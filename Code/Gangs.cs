namespace GtaSa;

/// <summary>
/// Gang territories: the turf each gang holds when the game starts, coloured on the radar like the game does it
/// (Grove Street green, Ballas purple, Vagos yellow, Aztecas turquoise). The people walking around in a gang's turf
/// are mostly its members (see <see cref="GtaPopulation"/>).
/// </summary>
public sealed class GtaGangs : Component
{
	[ConVar( "gtasa_turf", Saved = true, Help = "Show gang territories on the radar on San Andreas maps." )]
	public static bool ShowTurf { get; set; } = true;

	/// <summary>The game's gang numbers to their radar colours. Gangs without turf on the radar aren't listed.</summary>
	internal static readonly Dictionary<int, Color> Colours = new()
	{
		[0] = new Color( 0.62f, 0.16f, 0.78f, 0.45f ), // Ballas
		[1] = new Color( 0.12f, 0.72f, 0.12f, 0.45f ), // Grove Street Families
		[2] = new Color( 0.95f, 0.84f, 0.10f, 0.45f ), // Los Santos Vagos
		[7] = new Color( 0.10f, 0.74f, 0.84f, 0.45f ), // Varrios Los Aztecas
	};

	/// <summary>Turf of the gangs above, in GTA units, by gang.</summary>
	internal static List<(Vector3 Min, Vector3 Max, int Gang)> Turf { get; private set; } = new();

	bool shown;

	protected override void OnStart()
	{
		var mount = Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount;
		Turf = mount?.Turf.Where( t => Colours.ContainsKey( t.Gang ) ).ToList() ?? new();
	}

	protected override void OnUpdate()
	{
		if ( ShowTurf == shown ) return;
		shown = ShowTurf;

		GtaHud.RadarAreas.Clear();
		if ( shown )
			foreach ( var (min, max, gang) in Turf )
				GtaHud.RadarAreas.Add( (new Vector2( min.x, min.y ), new Vector2( max.x, max.y ), Colours[gang]) );
	}

	protected override void OnDestroy()
	{
		GtaHud.RadarAreas.Clear();
		Turf = new();
	}

	/// <summary>The gang whose turf a point (GTA units) is in, or null.</summary>
	internal static int? At( Vector3 gta )
	{
		foreach ( var (min, max, gang) in Turf )
			if ( gta.x >= min.x && gta.x <= max.x && gta.y >= min.y && gta.y <= max.y ) return gang;
		return null;
	}
}
