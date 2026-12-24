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

/// <summary>
/// A gang member. Hurt one and it pulls a gun and fires back, and its homies close by join in, like the game.
/// They follow whoever started it and keep shooting until that one is dead, gone or out of sight for a while.
/// </summary>
public sealed class GtaGangster : Component
{
	/// <summary>The game's gang number: 0 Ballas, 1 Grove Street Families, 2 Los Santos Vagos, ...</summary>
	[Property] public int Gang { get; set; } = -1;

	/// <summary>The gun the member has out, by the game's name (null while it's put away).</summary>
	[Sync( SyncFlags.FromHost )] public string Drawn { get; set; }

	/// <summary>Who the member is fighting.</summary>
	public GameObject Enemy { get; private set; }

	const float Range = 35; // metres: how far they shoot
	const float Rally = 30; // metres: how far a call for help carries

	GtaPed ped;
	GameObject gun;
	string held, weapon;
	TimeUntil nextShot;
	TimeSince sinceSeen;
	int burst;

	// The game hands gang members pistols and Micro SMGs; the gangs with money carry Tec-9s too.
	static readonly string[] Street = ["colt45", "colt45", "micro_uzi"], Moneyed = ["colt45", "micro_uzi", "tec9"];

	protected override void OnStart()
	{
		ped = GetComponent<GtaPed>();
		weapon = Random.Shared.FromArray( Gang is 5 or 6 ? Moneyed : Street );
	}

	/// <summary>Turn on someone (and, unless <paramref name="rally"/> is off, bring the gang members nearby along).</summary>
	public void Fight( GameObject target, bool rally = true )
	{
		if ( IsProxy || !target.IsValid() || target == GameObject || !ped.IsValid() || ped.Health <= 0 ) return;
		// The gang doesn't hold a stray bullet from one of its own against them.
		if ( target.GetComponent<GtaGangster>() is { } other && other.Gang == Gang ) return;

		var fresh = Enemy != target;
		Enemy = target;
		ped.Pursue = target;
		sinceSeen = 0;
		if ( fresh ) nextShot = Random.Shared.Float( 0.3f, 0.9f );
		Drawn = weapon;

		// Off the footpaths: the fight decides where to go now.
		GetComponent<GtaWalker>()?.Destroy();

		if ( !rally ) return;
		foreach ( var homie in Scene.GetAllComponents<GtaGangster>() )
			if ( homie != this && homie.Gang == Gang && homie.Enemy != target && homie.WorldPosition.Distance( WorldPosition ) < Rally * GtaConvert.Scale )
				homie.Fight( target, false );
	}

	void CalmDown()
	{
		Enemy = null;
		Drawn = null;
		if ( ped.IsValid() && ped.Pursue.IsValid() ) ped.Pursue = null;
	}

	protected override void OnUpdate()
	{
		if ( held != Drawn )
		{
			held = Drawn;
			gun?.Destroy();
			gun = GtaCop.InHand( this, held );
		}

		if ( IsProxy || !ped.IsValid() ) return;
		if ( ped.Health <= 0 ) { gun?.Destroy(); return; }
		if ( Enemy is null ) return;

		var target = Enemy;
		if ( !target.IsValid() || Dead( target ) || target.WorldPosition.Distance( WorldPosition ) > 120 * GtaConvert.Scale || sinceSeen > 20 )
		{
			CalmDown();
			return;
		}

		if ( ped.IsSeated || !nextShot ) return;

		var from = WorldPosition + Vector3.Up * 55;
		var aim = target.WorldPosition + Vector3.Up * 45;
		if ( from.Distance( aim ) > Range * GtaConvert.Scale ) return;

		var los = Scene.Trace.Ray( from, aim ).IgnoreGameObjectHierarchy( GameObject ).IgnoreGameObjectHierarchy( target )
			.WithoutTags( "player", "npc", "ragdoll", "debris", "trigger" ).Run();
		if ( los.Hit ) { nextShot = 0.4f; return; }
		sinceSeen = 0;

		// Pistols a shot at a time; the SMGs in short bursts.
		var smg = Drawn is "micro_uzi" or "tec9";
		if ( smg && burst <= 0 ) burst = Random.Shared.Int( 3, 6 );
		burst--;
		nextShot = smg && burst > 0 ? 0.1f : Random.Shared.Float( 0.6f, 1.2f );

		WorldRotation = Rotation.FromYaw( Rotation.LookAt( (aim - from).WithZ( 0 ) ).Yaw() );
		Fire( from, Drawn );

		// Gang members aren't marksmen, and the further off you are the more they miss.
		var chance = (smg ? 0.25f : 0.4f) - from.Distance( aim ) / (Range * GtaConvert.Scale) * 0.25f;
		if ( Random.Shared.Float() > chance ) return;

		var info = new DamageInfo( smg ? 3 : 5, GameObject, gun ) { Position = aim, Tags = { "bullet" } };
		foreach ( var victim in target.Components.GetAll<Component.IDamageable>().ToList() ) victim.OnDamage( info );
	}

	static bool Dead( GameObject target ) => target.GetComponent<GtaPed>() is { } p && p.Health <= 0;

	protected override void OnDestroy() => gun?.Destroy();

	[Rpc.Broadcast]
	void Fire( Vector3 from, string model )
	{
		if ( GtaWeaponSounds.Shot( model ) is not { } path || SoundFile.Load( path ) is not { } file ) return;
		var sound = Sound.PlayFile( file );
		if ( sound.IsValid() ) sound.Position = from;
	}
}
