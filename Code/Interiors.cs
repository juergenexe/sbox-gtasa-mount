using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// The game's doors into its interiors: shops, bars, the police stations, Ammu-Nation, the gyms and the rest. Walk
/// into a yellow arrow in the street and you're inside (the game keeps its interiors off on their own, mostly high
/// above the map); walk into the one by the door inside and you're back out where you came in.
///
/// An interior is only built while someone is in it, on their own machine: several of the game's interiors share
/// the same space, told apart only by their number.
/// </summary>
public sealed class GtaInteriors : Component
{
	/// <summary>The interior the local player is in (the game's number), or 0 out in the streets.</summary>
	public static int Current { get; private set; }

	/// <summary>The name of the door the local player came in by (the game's, such as FDBURG or AMMUN1), or null outside.</summary>
	public static string Place { get; private set; }

	/// <summary>Where that door is out in the street, for a safehouse to put you back at.</summary>
	public static (Vector3 Position, float Yaw)? Doorstep { get; private set; }

	GtaSaMount mount;
	List<EnexFile.Marker> markers = new();
	readonly List<GameObject> arrows = new();
	readonly List<Model> keep = new();
	GameObject built;
	EnexFile.Marker? cameFrom;
	TimeSince sinceMoved;
	bool armed = true;

	protected override void OnStart()
	{
		Current = 0;
		Place = null;
		Doorstep = null;
		mount = Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount;
		if ( mount is null ) return;

		// Only doors that lead somewhere: a name with a marker on each side, and the far side has something built.
		var all = mount.Entrances.Where( m => m.Name.Length > 0 ).ToList();
		markers = all.Where( m => all.Any( o => o.Name == m.Name && o.Interior != m.Interior ) ).ToList();

		foreach ( var marker in markers.Where( m => m.Interior == 0 ) )
			arrows.Add( Arrow( marker ) );

		AddBlips();
	}

	/// <summary>Radar and map icons for the places the game marks: shops, food, gyms, safehouses and the like.</summary>
	static readonly (string Prefix, string Icon)[] Icons =
	[
		("AMMUN", "radar_ammugun"), ("FDBURG", "radar_burgerShot"), ("FDCHICK", "radar_chicken"), ("FDPIZA", "radar_pizza"),
		("FDDONUT", "radar_dateFood"), ("DINER", "radar_diner"), ("TSDINER", "radar_diner"), ("BARBER", "radar_barbers"),
		("TATTO", "radar_tattoo"), ("CS", "radar_tshirt"), ("CLOTH", "radar_tshirt"), ("LACS", "radar_tshirt"), ("GYM", "radar_gym"),
		("BAR", "radar_dateDrink"), ("UFOBAR", "radar_dateDrink"), ("STRIP", "radar_dateDisco"), ("LASTRIP", "radar_dateDisco"),
		("CARLS", "radar_saveGame"), ("SV", "radar_saveGame"), ("CASINO", "radar_mafiaCasino"), ("MAFCAS", "radar_mafiaCasino"),
		("TRICAS", "radar_triadsCasino"), ("POLICE", "radar_police"), ("BIKESCH", "radar_school"), ("DRIVES", "radar_school"),
		("CARMOD", "radar_modGarage"), ("X7_11", "radar_dateFood"), ("X711", "radar_dateFood"),
	];

	void AddBlips()
	{
		foreach ( var marker in markers.Where( m => m.Interior == 0 ) )
		{
			var name = marker.Name.ToUpperInvariant();
			var icon = Icons.FirstOrDefault( i => name.StartsWith( i.Prefix ) ).Icon;
			if ( icon is null ) continue;
			var at = GtaConvert.Position( marker.Position );
			// One icon per place: some have several doors side by side.
			if ( GtaHud.Blips.Any( b => b.Icon == icon && b.Position.Distance( at ) < 2000 ) ) continue;
			GtaHud.Blips.Add( (at, icon, Color.White) );
		}
	}

	protected override void OnDestroy()
	{
		Current = 0;
		Place = null;
		GtaHud.Blips.RemoveAll( b => b.Icon is not null && Icons.Any( i => i.Icon == b.Icon ) );
		built?.Destroy();
	}

	/// <summary>The yellow arrow that marks a door, turning slowly over the spot.</summary>
	GameObject Arrow( EnexFile.Marker marker )
	{
		var go = new GameObject( GameObject, true, $"enex {marker.Name}" );
		go.Flags |= GameObjectFlags.NotNetworked;
		go.WorldPosition = GtaConvert.Position( marker.Position ) + Vector3.Up * 40;
		var renderer = go.AddComponent<ModelRenderer>();
		renderer.Model = Model.Load( "models/arrow.vmdl" );
		renderer.Tint = new Color( 1f, 0.85f, 0.1f );
		renderer.RenderType = ModelRenderer.ShadowRenderType.Off;
		go.WorldScale = 0.4f;
		return go;
	}

	protected override void OnUpdate()
	{
		// Turning, nose down, like the game's.
		var spin = Rotation.FromYaw( Time.Now * 90 ) * Rotation.FromPitch( 90 );
		foreach ( var arrow in arrows )
			if ( arrow.IsValid() ) arrow.Enabled = Current == 0;
		if ( Current == 0 )
			foreach ( var arrow in arrows )
				if ( arrow.IsValid() ) arrow.WorldRotation = spin;

		var player = Scene.GetAllComponents<PlayerController>().FirstOrDefault( p => !p.IsProxy );
		if ( !player.IsValid() || sinceMoved < 1.5f ) return;
		if ( player.GameObject.GetComponentInParent<BaseChair>() is not null ) return;

		var at = GtaConvert.ToGta( player.WorldPosition );
		var touching = markers.Where( m => m.Interior == Current && Touching( m, at ) ).ToList();

		// You come out standing on (or next to) the door's marker: it only works again once you've stepped off,
		// like the game, or you'd bounce in and out forever.
		if ( !armed )
		{
			armed = touching.Count == 0;
			return;
		}

		foreach ( var marker in touching )
		{
			if ( !Open( marker ) ) continue;
			Use( marker, player );
			return;
		}
	}

	/// <summary>Inside the marker's box (turned by its angle), near its floor.</summary>
	static bool Touching( EnexFile.Marker marker, RwVec3 at )
	{
		var dx = at.X - marker.Position.X;
		var dy = at.Y - marker.Position.Y;
		if ( MathF.Abs( at.Z - marker.Position.Z ) > 2.5f ) return false;
		var a = -marker.Angle; // the marker's angle is in radians (its exit heading is in degrees)
		var lx = dx * MathF.Cos( a ) - dy * MathF.Sin( a );
		var ly = dx * MathF.Sin( a ) + dy * MathF.Cos( a );
		// Half a metre of slack all round: many sit half in the door frame, where a player can't stand.
		return MathF.Abs( lx ) <= MathF.Max( marker.Width, 1.2f ) * 0.5f + 0.5f && MathF.Abs( ly ) <= MathF.Max( marker.Depth, 1.2f ) * 0.5f + 0.5f;
	}

	/// <summary>Some places keep hours (open to close, in game hours; 0 to 24 is always).</summary>
	static bool Open( EnexFile.Marker marker )
	{
		if ( marker.Open == marker.Close || (marker.Open == 0 && marker.Close >= 24) ) return true;
		var hour = GtaTimeCycle.Current?.Hour ?? 12;
		return marker.Open < marker.Close ? hour >= marker.Open && hour < marker.Close : hour >= marker.Open || hour < marker.Close;
	}

	void Use( EnexFile.Marker marker, PlayerController player )
	{
		EnexFile.Marker target;
		if ( marker.Interior == 0 )
		{
			// In from the street: to the interior's side of the door, remembering which door it was.
			if ( markers.FirstOrDefault( o => o.Name == marker.Name && o.Interior != 0 ) is not { Name: not null } inside ) return;
			cameFrom = marker;
			target = inside;
		}
		else if ( cameFrom is { } back && back.Name == marker.Name )
		{
			// Back out the door you came in by.
			target = back;
		}
		else
		{
			// Some other way in (spawned inside, or a door between interiors): the nearest of its other ends.
			var others = markers.Where( o => o.Name == marker.Name && o.Interior != marker.Interior ).ToList();
			if ( others.Count == 0 ) return;
			target = others.OrderBy( o => o.Interior == 0 ? 0 : 1 ).First();
		}

		Show( target.Interior );
		Move( player, target );
		if ( target.Interior == 0 ) cameFrom = null;
		Place = target.Interior == 0 ? null : target.Name.ToUpperInvariant();
		var street = target.Interior == 0 ? (EnexFile.Marker?)null : cameFrom ?? markers.FirstOrDefault( o => o.Name == target.Name && o.Interior == 0 );
		Doorstep = street is { } d && d.Name is not null ? (GtaConvert.Position( d.Out ), d.OutAngle) : null;
	}

	/// <summary>Straight inside the nearest of the game's places whose door name starts with this (AMMUN, FDBURG, GYM...).</summary>
	[ConCmd( "gtasa_goto", Help = "Go inside the nearest place whose door name starts with this, e.g. gtasa_goto ammun, or gtasa_goto out" )]
	public static void GoTo( string name )
	{
		var self = Game.ActiveScene?.GetAllComponents<GtaInteriors>().FirstOrDefault();
		var player = Game.ActiveScene?.GetAllComponents<PlayerController>().FirstOrDefault( p => !p.IsProxy );
		if ( self is null || !player.IsValid() ) return;

		if ( name.Equals( "out", StringComparison.OrdinalIgnoreCase ) )
		{
			var exit = self.markers.FirstOrDefault( m => m.Interior == Current && m.Name.ToUpperInvariant() == Place );
			if ( exit.Name is not null ) self.Use( exit, player );
			return;
		}

		var door = self.markers.Where( m => m.Interior == 0 && m.Name.StartsWith( name, StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( m => GtaConvert.Position( m.Position ).Distance( player.WorldPosition ) ).FirstOrDefault();
		if ( door.Name is not null ) self.Use( door, player );
	}

	/// <summary>Build the interior about to be entered, and pull down the one being left.</summary>
	void Show( int interior )
	{
		if ( interior == Current ) return;
		built?.Destroy();
		built = null;
		keep.Clear();
		Current = interior;
		if ( interior == 0 || mount is null ) return;

		var placements = mount.InteriorPlacements( interior );
		if ( placements.Count == 0 ) return;
		built = new MapBuilder( mount, $"{GtaSaMount.MountIdent}/interiors/{interior}", null, keep ).BuildPart( $"interior_{interior}", placements );
		built.Flags |= GameObjectFlags.NotNetworked | GameObjectFlags.NotSaved;
		built.SetParent( GameObject, true );
	}

	void Move( PlayerController player, EnexFile.Marker target )
	{
		sinceMoved = 0;
		armed = false;
		player.WorldPosition = GtaConvert.Position( target.Out ) + Vector3.Up * 8;
		if ( player.Body is { } body ) body.Velocity = 0;
		// The game's angles are headings from north, which is s&box's yaw from +x.
		player.EyeAngles = new Angles( 0, target.OutAngle, 0 );
		player.WorldRotation = Rotation.FromYaw( target.OutAngle );
	}
}
