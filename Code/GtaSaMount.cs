using System.Collections.Concurrent;
using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// Mounts an installed copy of Grand Theft Auto: San Andreas (PC, Steam): models, textures, ped skeletons
/// and animations, NPC prefabs, sounds and voice lines, and the map as playable scenes.
/// Nothing from the game is shipped with this project: everything is read from the user's own install
/// when it is used.
///
///   mount://gtasa/vehicles/infernus.vmdl, peds/..., weapons/..., objects/&lt;ide&gt;/...
///   mount://gtasa/peds/&lt;ped&gt;/skeleton.skel, peds/&lt;ped&gt;/npc.ag, peds/&lt;ped&gt;/anims/...
///   mount://gtasa/anims/&lt;ifp&gt;/&lt;anim&gt;.anim       every game animation, on a reference ped
///   mount://gtasa/sounds/&lt;package&gt;/bank_###/##.vsnd
///   mount://gtasa/maps/san_andreas.scene, los_santos, san_fierro, las_venturas, countryside
///   entities/npcs/gtasa_&lt;ped&gt;.prefab
/// </summary>
public sealed class GtaSaMount : BaseGameMount
{
	public const long AppId = 12120;
	public const string MountIdent = "gtasa";

	/// <summary>The ped whose skeleton the shared animation library is built on.</summary>
	const string ReferencePed = "male01";

	public override string Ident => MountIdent;
	public override string Title => "Grand Theft Auto: San Andreas";
	public override long? SteamAppId => AppId;

	BaseFileSystem _fs;

	/// <summary>Relative path (any case) to the path as the file system spells it.</summary>
	readonly Dictionary<string, string> _files = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>File name (e.g. "infernus.dff", "vehicle.txd") to where its bytes live. First source wins.</summary>
	readonly Dictionary<string, ContentRef> _content = new( StringComparer.OrdinalIgnoreCase );

	readonly Dictionary<string, IdeFile.ModelDef> _models = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<int, IdeFile.ModelDef> _modelsById = new();
	readonly Dictionary<string, string> _txdParents = new( StringComparer.OrdinalIgnoreCase );
	Dictionary<string, AnimGroupFile.Group> _animGroups = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>ifp name (e.g. "ped", "gangs") to its file.</summary>
	readonly Dictionary<string, ContentRef> _ifpSources = new( StringComparer.OrdinalIgnoreCase );

	readonly ConcurrentDictionary<string, Lazy<TxdFile>> _txds = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, Lazy<GtaTexture>> _textures = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, Lazy<Material>> _materials = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, Lazy<IfpFile>> _ifps = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, Lazy<PedRig>> _rigs = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, Lazy<PedMoves>> _moves = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, PedMoves> _moveNames = new( StringComparer.OrdinalIgnoreCase );

	Dictionary<string, HandlingFile.Entry> _handling = new( StringComparer.OrdinalIgnoreCase );

	Lazy<Dictionary<string, ColModel>> _collisions;
	Lazy<List<RwVec3[]>> _water;

	internal SfxArchive Sfx { get; private set; }

	List<TimeCycFile.Weather> _timeCycle;
	List<int[]> _fontWidths;
	GxtFile _gxt;
	List<ZoneFile.Zone> _zones;

	/// <summary>The game's English text (text/american.gxt), by key: zone names, vehicle names, ...</summary>
	internal GxtFile Text => _gxt ??= _files.TryGetValue( "text/american.gxt", out var path )
		? GxtFile.Parse( _fs.ReadAllBytes( path ).ToArray() )
		: GxtFile.Parse( Array.Empty<byte>() );

	/// <summary>A railway line from data/Paths (tracks.dat is the main loop): its points in the game's coordinates, w = 1 at a station.</summary>
	internal List<Vector4> Track( string file )
	{
		var points = new List<Vector4>();
		if ( !_files.TryGetValue( $"data/paths/{file}", out var path ) ) return points;
		var lines = ReadText( path ).Split( '\n' );
		static float F( string v ) => float.TryParse( v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f ) ? f : 0;
		foreach ( var raw in lines.Skip( 1 ) )
		{
			var t = raw.Split( [' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries );
			if ( t.Length >= 3 ) points.Add( new Vector4( F( t[0] ), F( t[1] ), F( t[2] ), t.Length > 3 ? F( t[3] ) : 0 ) );
		}
		return points;
	}

	/// <summary>A prop's physics from data/object.dat: what it weighs, how hard a knock tears it loose, what it does.</summary>
	internal readonly record struct ObjectPhysics( float Mass, float Uproot, int DamageEffect, int Response );

	Dictionary<string, ObjectPhysics> _objectData;

	/// <summary>The physics of a prop that can be knocked over or broken, or null for a fixed one.</summary>
	internal ObjectPhysics? Breakable( string model )
	{
		if ( _objectData is null )
		{
			_objectData = new( StringComparer.OrdinalIgnoreCase );
			if ( _files.TryGetValue( "data/object.dat", out var path ) )
			{
				foreach ( var raw in ReadText( path ).Split( '\n' ) )
				{
					var line = raw.Split( ';' )[0].Trim();
					if ( line.Length == 0 || line.StartsWith( '*' ) ) continue;
					var t = line.Split( [',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries );
					if ( t.Length < 10 ) continue;
					static float F( string v ) => float.TryParse( v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f ) ? f : 0;
					var mass = F( t[1] );
					// The game's "won't move" values: walls and the like listed only for their collision effects.
					if ( mass <= 0 || mass >= 99999 ) continue;
					_objectData[t[0]] = new ObjectPhysics( mass, F( t[6] ), (int)F( t[8] ), (int)F( t[9] ) );
				}
			}
		}
		return _objectData.TryGetValue( model ?? "", out var info ) ? info : null;
	}

	/// <summary>The name of the area a GTA-space point is in (Ganton, Idlewood, ...): the smallest zone holding it.</summary>
	internal string ZoneName( Vector3 gta )
	{
		_zones ??= _files.TryGetValue( "data/info.zon", out var path ) ? ZoneFile.Parse( ReadText( path ) ) : new();
		ZoneFile.Zone? best = null;
		foreach ( var z in _zones )
		{
			if ( gta.x < z.Min.x || gta.x > z.Max.x || gta.y < z.Min.y || gta.y > z.Max.y || gta.z < z.Min.z || gta.z > z.Max.z ) continue;
			if ( best is null || z.Area < best.Value.Area ) best = z;
		}
		return best is { } b ? Text[b.TextKey] : null;
	}

	PopCycleFile _popCycle;
	Dictionary<string, int> _zoneTypes;
	List<ZoneFile.Zone> _cities;

	/// <summary>The game's population cycle (popcycle.dat, cargrp.dat, pedgrp.dat), or null without them.</summary>
	internal PopCycleFile PopCycle
	{
		get
		{
			if ( _popCycle is not null ) return _popCycle;
			if ( !_files.TryGetValue( "data/popcycle.dat", out var pop ) || !_files.TryGetValue( "data/cargrp.dat", out var cars )
				|| !_files.TryGetValue( "data/pedgrp.dat", out var peds ) ) return null;
			try { _popCycle = PopCycleFile.Parse( ReadText( pop ), ReadText( cars ), ReadText( peds ) ); }
			catch ( Exception e ) { Log.Warning( $"[gtasa] Population cycle: {e.Message}" ); }
			return _popCycle;
		}
	}

	/// <summary>
	/// The population type of the area a GTA-space point is in: the type the mission script gives the smallest zone
	/// around it that has one. Countryside where none does.
	/// </summary>
	internal int ZoneTypeAt( Vector3 gta )
	{
		_zones ??= _files.TryGetValue( "data/info.zon", out var path ) ? ZoneFile.Parse( ReadText( path ) ) : new();
		if ( _zoneTypes is null )
		{
			_zoneTypes = new( StringComparer.OrdinalIgnoreCase );
			if ( _files.TryGetValue( "data/script/main.scm", out var scm ) )
			{
				try { _zoneTypes = PopCycleFile.ZoneTypesFromScript( _fs.ReadAllBytes( scm ).ToArray() ); }
				catch ( Exception e ) { Log.Warning( $"[gtasa] Zone types: {e.Message}" ); }
			}
		}

		int? best = null;
		var area = float.MaxValue;
		foreach ( var z in _zones )
		{
			if ( z.Name is null || !_zoneTypes.TryGetValue( z.Name, out var type ) || z.Area >= area ) continue;
			if ( gta.x < z.Min.x || gta.x > z.Max.x || gta.y < z.Min.y || gta.y > z.Max.y || gta.z < z.Min.z || gta.z > z.Max.z ) continue;
			best = type;
			area = z.Area;
		}
		return best ?? 3;
	}

	/// <summary>Which city a GTA-space point is in, from data/map.zon: 0 Los Santos (and the country), 1 San Fierro, 2 Las Venturas.</summary>
	internal int CityAt( Vector3 gta )
	{
		_cities ??= _files.TryGetValue( "data/map.zon", out var path ) ? ZoneFile.Parse( ReadText( path ) ) : new();
		foreach ( var z in _cities )
			if ( gta.x >= z.Min.x && gta.x <= z.Max.x && gta.y >= z.Min.y && gta.y <= z.Max.y )
				return Math.Clamp( z.Level - 1, 0, 2 );
		return 0;
	}

	/// <summary>Whether a vehicle model can drive in traffic: the game has it, and the mount makes a drivable prefab of it.</summary>
	internal bool IsTrafficCar( string model ) => _models.TryGetValue( model, out var d ) && d.Kind == "vehicles"
		&& d.VehicleType is "car" or "mtruck" or "quad" && _content.ContainsKey( $"{d.Model}.dff" );

	/// <summary>A ped model the game has (with its .dff), by name.</summary>
	internal bool HasPed( string model ) => _models.TryGetValue( model, out var d ) && d.Kind == "peds" && _content.ContainsKey( $"{d.Model}.dff" );

	/// <summary>
	/// The proportional character widths from data/fonts.dat, one table of 208 per font, in the file's order
	/// (the gothic font in font2.txd first, then the subtitle font in font1.txd).
	/// </summary>
	internal List<int[]> FontWidths()
	{
		if ( _fontWidths is not null ) return _fontWidths;
		_fontWidths = new();
		if ( !_files.TryGetValue( "data/fonts.dat", out var path ) ) return _fontWidths;

		List<int> current = null;
		var inProp = false;
		foreach ( var raw in ReadText( path ).Split( '\n' ) )
		{
			var line = raw.Split( '#' )[0].Trim();
			if ( line.Length == 0 ) continue;
			if ( line.StartsWith( '[' ) )
			{
				inProp = line == "[PROP]";
				if ( inProp ) _fontWidths.Add( (current = new List<int>()).ToArray() );
				continue;
			}
			if ( !inProp || current is null ) continue;
			foreach ( var token in line.Split( (char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries ) )
				if ( int.TryParse( token, out var w ) ) current.Add( w );
			if ( current.Count >= 208 ) _fontWidths[^1] = current.Take( 208 ).ToArray();
		}

		_fontWidths.RemoveAll( t => t.Length < 208 );
		return _fontWidths;
	}

	/// <summary>Every weather in data/timecyc.dat, for the map's day and night.</summary>
	internal List<TimeCycFile.Weather> TimeCycle => _timeCycle ??= _files.TryGetValue( "data/timecyc.dat", out var path )
		? TimeCycFile.Parse( ReadText( path ) )
		: new();

	RadioLibrary _radio;

	/// <summary>The radio stations, indexed the first time a car radio is switched on.</summary>
	internal RadioLibrary Radio => _radio ??= RadioLibrary.Read( name =>
		_files.TryGetValue( $"audio/streams/{name}", out var actual ) ? () => _fs.OpenRead( actual ) : null );
	internal VoiceCasting Voices { get; private set; }

	public static string ResourcePath( string relative, string extension ) => $"mount://{MountIdent}/{relative}{extension}";
	public static string SkeletonPath( string ped ) => $"peds/{ped.ToLowerInvariant()}/skeleton";
	public static string GraphPath( string ped ) => $"peds/{ped.ToLowerInvariant()}/npc";
	public static string PlayerGraphPath( string ped ) => $"peds/{ped.ToLowerInvariant()}/player";
	public static string ClipPath( string ped, string ifp, string anim ) => $"peds/{ped}/anims/{ifp}/{anim}".ToLowerInvariant();
	internal string SoundPath( SfxArchive.Sound s ) => $"sounds/{Sfx.Packages[s.Package].ToLowerInvariant()}/bank_{s.Bank:000}/{s.Index:00}";

	protected override void Initialize( InitializeContext context )
	{
		if ( !context.IsAppInstalled( AppId ) )
			return;

		_fs = context.GetFileSystem( AppId );
		if ( _fs is null )
			return;

		foreach ( var file in _fs.FindFile( "", "*", true ) )
		{
			var rel = file.Replace( '\\', '/' ).TrimStart( '/' );
			_files.TryAdd( rel, rel );
		}

		IsInstalled = _files.ContainsKey( "models/gta3.img" );
	}

	protected override Task Mount( MountContext context )
	{
		// Mounting again starts over: lookups cached while nothing was indexed would otherwise stay "not found".
		_content.Clear(); _models.Clear(); _modelsById.Clear(); _txdParents.Clear(); _ifpSources.Clear(); _moveNames.Clear();
		_txds.Clear(); _textures.Clear(); _materials.Clear(); _ifps.Clear(); _rigs.Clear(); _moves.Clear();
		_timeCycle = null; _fontWidths = null; _gxt = null; _zones = null; _paths = null; _trafficCars = null; _civilians = null; _turf = null; _carCols = null; _pickups = null; _popCycle = null; _zoneTypes = null; _cities = null; _interiors = null; _enex = null;

		IndexArchives();
		IndexLooseFiles();
		ReadItemDefinitions();
		ReadAnimGroups();
		ReadHandling();
		ReadSounds();

		_collisions = new( LoadCollisions );
		_water = new( () => _files.TryGetValue( "data/water.dat", out var w ) ? WaterFile.Parse( ReadText( w ) ) : new() );
		Voices = new VoiceCasting( this );

		// MountContext is a ref struct, so it can't be captured by a lambda: collect first, then add.
		var registered = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var pending = new List<(ResourceType Type, string Path, ResourceLoader Loader)>();
		void Add( ResourceType type, string path, ResourceLoader loader )
		{
			if ( registered.Add( $"{type}:{path}" ) ) pending.Add( (type, path, loader) );
		}

		RegisterModels( Add );
		RegisterAnimationLibrary( Add );
		RegisterSounds( Add );

		foreach ( var map in MapSceneLoader.Maps )
			Add( ResourceType.Scene, map.Path, new MapSceneLoader( map.Region ) );

		foreach ( var (type, path, loader) in pending )
			context.Add( type, path, loader );

		Log.Info( $"[gtasa] Mounted {pending.Count} resources" );
		IsMounted = true;
		return Task.CompletedTask;
	}

	// ---------------------------------------------------------------- indexing

	void IndexArchives()
	{
		// Same priority as the game: the main world archive first, then interiors, then the rest.
		var order = new[] { "models/gta3.img", "models/gta_int.img", "models/player.img", "models/cutscene.img", "anim/anim.img" };
		var archives = order.Where( _files.ContainsKey )
			.Concat( _files.Keys.Where( f => f.EndsWith( ".img", StringComparison.OrdinalIgnoreCase ) && !order.Contains( f, StringComparer.OrdinalIgnoreCase ) ) )
			.ToList();

		foreach ( var path in archives )
		{
			var actual = _files[path];
			ImgArchive img;
			try
			{
				img = ImgArchive.TryOpen( System.IO.Path.GetFileNameWithoutExtension( path ).ToLowerInvariant(), () => _fs.OpenRead( actual ) );
			}
			catch ( Exception e )
			{
				Log.Warning( $"[gtasa] Skipping {path}: {e.Message}" );
				continue;
			}

			if ( img is null ) continue;

			var isAnim = path.StartsWith( "anim/", StringComparison.OrdinalIgnoreCase );
			foreach ( var entry in img.Entries )
			{
				var source = new ContentRef( img, entry, null );
				if ( entry.Name.EndsWith( ".ifp", StringComparison.OrdinalIgnoreCase ) )
				{
					if ( isAnim ) _ifpSources.TryAdd( System.IO.Path.GetFileNameWithoutExtension( entry.Name ), source );
					continue;
				}
				_content.TryAdd( entry.Name, source );
			}
		}
	}

	void IndexLooseFiles()
	{
		foreach ( var (rel, actual) in _files )
		{
			var source = new ContentRef( null, default, actual );

			if ( rel.StartsWith( "anim/", StringComparison.OrdinalIgnoreCase ) && rel.EndsWith( ".ifp", StringComparison.OrdinalIgnoreCase ) )
			{
				_ifpSources.TryAdd( System.IO.Path.GetFileNameWithoutExtension( rel ), source );
				continue;
			}

			// models/generic/vehicle.txd, models/generic/*.dff, models/particle.txd, models/coll/*.col, ...
			if ( !rel.StartsWith( "models/", StringComparison.OrdinalIgnoreCase ) ) continue;
			var ext = System.IO.Path.GetExtension( rel ).ToLowerInvariant();
			if ( ext is ".dff" or ".txd" or ".col" )
				_content.TryAdd( System.IO.Path.GetFileName( rel ), source );
		}
	}

	void ReadItemDefinitions()
	{
		foreach ( var (rel, actual) in _files )
		{
			if ( !rel.StartsWith( "data/", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( !rel.EndsWith( ".ide", StringComparison.OrdinalIgnoreCase ) ) continue;

			try
			{
				IdeFile.Parse( ReadText( actual ), System.IO.Path.GetFileNameWithoutExtension( rel ).ToLowerInvariant(), _models, _modelsById, _txdParents );
			}
			catch ( Exception e )
			{
				Log.Warning( $"[gtasa] Could not read {rel}: {e.Message}" );
			}
		}
	}

	void ReadAnimGroups()
	{
		if ( _files.TryGetValue( "data/animgrp.dat", out var path ) )
			_animGroups = AnimGroupFile.Parse( ReadText( path ) );
	}

	void ReadHandling()
	{
		if ( !_files.TryGetValue( "data/handling.cfg", out var path ) ) return;
		try { _handling = HandlingFile.Parse( ReadText( path ) ); }
		catch ( Exception e ) { Log.Warning( $"[gtasa] Could not read handling.cfg: {e.Message}" ); }
	}

	void ReadSounds()
	{
		if ( !_files.TryGetValue( "audio/config/pakfiles.dat", out var paks ) ) return;
		if ( !_files.TryGetValue( "audio/config/banklkup.dat", out var lookup ) ) return;

		try
		{
			Sfx = SfxArchive.Read( _fs.ReadAllBytes( paks ).ToArray(), _fs.ReadAllBytes( lookup ).ToArray(), name =>
				_files.TryGetValue( $"audio/sfx/{name}", out var actual ) ? () => _fs.OpenRead( actual ) : null );
		}
		catch ( Exception e )
		{
			Log.Warning( $"[gtasa] Could not read the sound banks: {e.Message}" );
		}
	}

	string ReadText( string actualPath ) => System.Text.Encoding.ASCII.GetString( _fs.ReadAllBytes( actualPath ).ToArray() );

	// ---------------------------------------------------------------- registration

	void RegisterModels( Action<ResourceType, string, ResourceLoader> add )
	{
		foreach ( var (fileName, source) in _content )
		{
			if ( !fileName.EndsWith( ".dff", StringComparison.OrdinalIgnoreCase ) ) continue;

			var model = System.IO.Path.GetFileNameWithoutExtension( fileName ).ToLowerInvariant();
			_models.TryGetValue( model, out var def );

			var path = def is null ? $"{source.Archive?.Name ?? "generic"}/{model}"
				: def.Kind == "objects" ? $"objects/{def.Source}/{model}"
				: $"{def.Kind}/{model}";

			add( ResourceType.Model, path, new GtaModelLoader( source, def?.Txd ?? model, def ) );

			if ( def?.Kind == "peds" ) RegisterPed( add, model, def );
			if ( def?.Kind == "vehicles" ) RegisterVehicle( add, model, def, source );
		}

		RegisterWeapons( add );
		RegisterPlayer( add );
	}

	/// <summary>The player's model name: peds/cj.vmdl, with its skeleton, animations and prefab like any ped.</summary>
	public const string PlayerModel = "cj";

	/// <summary>The player's own walk cycles from ped.ifp; the game picks these in code rather than from animgrp.dat.</summary>
	static readonly PedMoves PlayerMoves = new( ("ped", "IDLE_stance"), ("ped", "WALK_player"), ("ped", "run_player"), ("ped", "sprint_civi"), 0, 0, 0 );

	void RegisterPlayer( Action<ResourceType, string, ResourceLoader> add )
	{
		if ( !_content.ContainsKey( $"{PlayerModelLoader.SkeletonModel}.dff" ) || !_models.TryGetValue( "null", out var player ) ) return;

		add( ResourceType.Model, $"peds/{PlayerModel}", new PlayerModelLoader( PlayerModelLoader.StartingClothes ) );
		RegisterPed( add, PlayerModel, player with { Model = PlayerModel } );
	}

	PathNetwork _paths;
	List<string> _trafficCars, _civilians;

	/// <summary>The game's road and footpath network (data/Paths), read the first time something needs it.</summary>
	internal PathNetwork Paths => _paths ??= PathNetwork.Read( a =>
		_files.TryGetValue( $"data/Paths/NODES{a}.DAT", out var path ) ? _fs.ReadAllBytes( path ).ToArray() : null );

	/// <summary>Ordinary road cars for traffic: no emergency services, army, race or work vehicles.</summary>
	internal List<string> TrafficCars => _trafficCars ??= _models.Values
		.Where( d => d.Kind == "vehicles" && d.VehicleType == "car" && !NotTraffic.Contains( d.Model ) && _content.ContainsKey( $"{d.Model}.dff" ) )
		.Select( d => d.Model.ToLowerInvariant() ).Distinct().OrderBy( m => m ).ToList();

	static readonly HashSet<string> NotTraffic = new( StringComparer.OrdinalIgnoreCase )
	{
		"copcarla", "copcarsf", "copcarvg", "copcarru", "ambulan", "firetruk", "firela", "fbiranch", "fbitruck", "enforcer", "swatvan",
		"barracks", "patriot", "rhino", "securica", "hotring", "hotrina", "hotrinb", "bloodra", "monster", "monstera", "monsterb",
		"dumper", "dozer", "combine", "tug", "baggage", "caddy", "kart", "mower", "sweeper", "bandito", "vortex", "rcbandit", "rcbaron",
		"rcraider", "rcgoblin", "rctiger", "rccam", "vortex", "artict1", "artict2", "artict3", "petrotr", "freiflat", "freibox",
		"streak", "streakc", "freight", "tram", "utiltr1", "bagboxa", "bagboxb", "tugstair", "farmtr1", "packer", "hustler", "cement",
		"linerun", "roadtrain", "dft30", "flatbed", "towtruck", "trash", "romero", "stretch", "bus", "coach", "journey", "camper",
		"andromed", "at400", "hydra", "kart", "duneride", "sandking", "mrwhoop", "hotdog", "newsvan", "topfun", "boxville", "boxburg",
		"securica", "pony", "rumpo", "yankee", "mule", "benson", "berkley", "squalo",
	};

	/// <summary>Ordinary people for the streets: civilians, not cops, gangs or story characters.</summary>
	internal List<string> Civilians => _civilians ??= _models.Values
		.Where( d => d.Kind == "peds" && d.PedType is "CIVMALE" or "CIVFEMALE" && _content.ContainsKey( $"{d.Model}.dff" ) && !d.Model.StartsWith( "cs", StringComparison.OrdinalIgnoreCase ) )
		.Select( d => d.Model.ToLowerInvariant() ).Distinct().OrderBy( m => m ).ToList();

	/// <summary>Peds of one type from peds.ide, e.g. GANG2 (Grove Street Families) or COP.</summary>
	internal List<string> PedsOfType( string pedType ) => _models.Values
		.Where( d => d.Kind == "peds" && string.Equals( d.PedType, pedType, StringComparison.OrdinalIgnoreCase ) && _content.ContainsKey( $"{d.Model}.dff" ) )
		.Select( d => d.Model.ToLowerInvariant() ).Distinct().OrderBy( m => m ).ToList();

	(List<Color> Palette, Dictionary<string, List<(int Primary, int Secondary)>> Cars)? _carCols;

	/// <summary>The game's paint colours, and the paint jobs each car comes in.</summary>
	internal (List<Color> Palette, Dictionary<string, List<(int Primary, int Secondary)>> Cars) CarCols =>
		_carCols ??= _files.TryGetValue( "data/carcols.dat", out var path ) ? CarColsFile.Parse( ReadText( path ) ) : (new(), new());

	List<ScmPickups.Pickup> _pickups;

	/// <summary>The weapons, health, armour and bribes the game places around the map (see <see cref="ScmPickups"/>).</summary>
	internal List<ScmPickups.Pickup> Pickups
	{
		get
		{
			if ( _pickups is not null ) return _pickups;
			_pickups = new();
			if ( !_files.TryGetValue( "data/script/main.scm", out var scm ) ) return _pickups;
			try { _pickups = ScmPickups.Read( _fs.ReadAllBytes( scm ).ToArray() ); }
			catch ( Exception e ) { Log.Warning( $"[gtasa] Pickups: {e.Message}" ); }
			return _pickups;
		}
	}

	/// <summary>A model's name from its id in the .ide files.</summary>
	internal string ModelName( int id ) => _modelsById.TryGetValue( id, out var def ) ? def.Model : null;

	/// <summary>Where a model from the .ide files is served, or null.</summary>
	internal string ModelPath( string model )
	{
		if ( model is null || !_models.TryGetValue( model, out var def ) ) return null;
		return ResourcePath( def.Kind == "objects" ? $"objects/{def.Source}/{model}" : $"{def.Kind}/{model}", ".vmdl" );
	}

	List<(Vector3 Min, Vector3 Max, int Gang)> _turf;

	/// <summary>Gang turf at the start of the game: each zone box and the gang that holds it (see <see cref="GangTurf"/>).</summary>
	internal List<(Vector3 Min, Vector3 Max, int Gang)> Turf
	{
		get
		{
			if ( _turf is not null ) return _turf;
			_turf = new();
			if ( !_files.TryGetValue( "data/script/main.scm", out var scm ) || !_files.TryGetValue( "data/info.zon", out var zon ) ) return _turf;

			try
			{
				var owners = GangTurf.FromScript( _fs.ReadAllBytes( scm ).ToArray() );
				foreach ( var zone in ZoneFile.Parse( ReadText( zon ) ) )
					if ( zone.Name is not null && owners.TryGetValue( zone.Name, out var gang ) )
						_turf.Add( (zone.Min, zone.Max, gang) );
			}
			catch ( Exception e ) { Log.Warning( $"[gtasa] Gang turf: {e.Message}" ); }
			return _turf;
		}
	}

	internal ContentRef? FindContent( string fileName ) => _content.TryGetValue( fileName, out var source ) ? source : null;

	/// <summary>Body and wheel as their own models, and a drivable prefab for road cars.</summary>
	void RegisterVehicle( Action<ResourceType, string, ResourceLoader> add, string model, IdeFile.ModelDef def, ContentRef source )
	{
		add( ResourceType.Model, $"vehicles/{model}/body", new GtaModelLoader( source, def.Txd, def, VehiclePart.Body ) );
		if ( def.VehicleType is "heli" or "plane" )
			foreach ( var spinner in Spinners.Frames )
				add( ResourceType.Model, $"vehicles/{model}/{spinner}", new GtaModelLoader( source, def.Txd, def, VehiclePart.Spinner, spinner ) );
		if ( def.VehicleType is "bike" or "bmx" )
			foreach ( var wheel in Spinners.BikeWheels )
				add( ResourceType.Model, $"vehicles/{model}/{wheel}", new GtaModelLoader( source, def.Txd, def, VehiclePart.Spinner, wheel ) );

		// Most cars carry their own wheel; the rest name a separate wheel model by id.
		var wheelSource = source;
		var wheelDef = def;
		if ( def.WheelId > 0 && _modelsById.TryGetValue( def.WheelId, out var separate ) && _content.TryGetValue( $"{separate.Model}.dff", out var separateSource ) )
		{
			wheelSource = separateSource;
			wheelDef = separate with { Kind = "vehicles" };
		}
		add( ResourceType.Model, $"vehicles/{model}/wheel", new GtaModelLoader( wheelSource, wheelDef.Txd, wheelDef, VehiclePart.Wheel ) );
		add( ResourceType.Model, $"vehicles/{model}/rigged", new RiggedVehicleLoader( source, def, wheelSource, wheelDef ) );

		_handling.TryGetValue( def.HandlingId ?? model, out var handling );
		var title = string.IsNullOrEmpty( def.GameName ) ? model : $"{char.ToUpperInvariant( model[0] )}{model[1..]}";

		// Bikes, bicycles, boats, helicopters and planes drive with their own controls (see GtaCraft).
		if ( def.VehicleType is "bike" or "bmx" or "boat" or "heli" or "plane" )
		{
			var craft = new CraftPrefabLoader( model, title, source, def, handling );
			craft.Tags.Add( "item" );
			add( ResourceType.PrefabFile, $"entities/vehicles/gtasa_{model}.prefab", craft );
			return;
		}

		if ( def.VehicleType is not ("car" or "mtruck" or "quad") ) return;

		var prefab = new VehiclePrefabLoader( model, title, source, def, handling );
		prefab.Tags.Add( "item" );
		add( ResourceType.PrefabFile, $"entities/vehicles/gtasa_{model}.prefab", prefab );
	}

	void RegisterWeapons( Action<ResourceType, string, ResourceLoader> add )
	{
		foreach ( var stats in GtaWeaponStats.All )
		{
			if ( !_models.TryGetValue( stats.Model, out var def ) || def.Kind != "weapons" ) continue;
			if ( !_content.TryGetValue( $"{stats.Model}.dff", out var source ) ) continue;

			if ( !stats.Melee )
				add( ResourceType.Model, $"weapons/{stats.Model}_flash", new GtaModelLoader( source, def.Txd, def, VehiclePart.Flash ) );

			var prefab = new WeaponPrefabLoader( stats );
			prefab.Tags.Add( "weapon" );
			add( ResourceType.PrefabFile, $"entities/weapons/gtasa_{stats.Model}.prefab", prefab );
		}
	}

	void RegisterPed( Action<ResourceType, string, ResourceLoader> add, string model, IdeFile.ModelDef def )
	{
		var moves = model == PlayerModel ? PlayerMoves : MoveNames( def );
		_moveNames[model] = moves;

		add( ResourceType.AnimationSkeleton, SkeletonPath( model ), new PedSkeletonLoader( model ) );

		var clips = new List<(string, string)> { moves.Idle, moves.Walk, moves.Run, moves.Sprint, ("ped", PedGraphLoader.DeathAnim), ("ped", PedGraphLoader.SitAnim), ("ped", PedGraphLoader.FallAnim) };
		// Anyone can be played as (gtasa_skin), so every ped has the player's clips and graph too; they only load when used.
		clips.AddRange( PedGraphLoader.AllPlayerAnims );
		foreach ( var (ifp, anim) in clips )
		{
			var loop = !PedGraphLoader.PlaysOnce( anim );
			add( ResourceType.AnimationClip, ClipPath( model, ifp, anim ), new PedClipLoader( model, ifp, anim, loop ) );
		}

		add( ResourceType.AnimationGraph, GraphPath( model ), new PedGraphLoader( model ) );
		add( ResourceType.AnimationGraph, PlayerGraphPath( model ), new PedGraphLoader( model, player: true ) );

		var female = IsFemale( model, def );
		var title = $"{model} ({def.PedType?.ToLowerInvariant() ?? "ped"})";
		// GANG1 to GANG10 in peds.ide: the game's gangs 0 to 9.
		var gang = def.PedType is { Length: > 4 } t && t.StartsWith( "GANG", StringComparison.OrdinalIgnoreCase ) && int.TryParse( t[4..], out var n ) ? n - 1 : -1;
		var prefab = new PedPrefabLoader( model, title, female, gang );
		prefab.Tags.Add( "npc" );
		add( ResourceType.PrefabFile, $"entities/npcs/gtasa_{model}.prefab", prefab );
	}

	/// <summary>Every animation the game has, sampled onto the reference ped (bone names are shared by all peds).</summary>
	void RegisterAnimationLibrary( Action<ResourceType, string, ResourceLoader> add )
	{
		if ( !_models.TryGetValue( ReferencePed, out var reference ) || reference.Kind != "peds" ) return;

		foreach ( var ifpName in _ifpSources.Keys.ToList() )
		{
			var ifp = GetIfp( ifpName );
			if ( ifp is null ) continue;

			foreach ( var anim in ifp.Animations )
				add( ResourceType.AnimationClip, $"anims/{ifpName}/{anim.Name}".ToLowerInvariant(), new PedClipLoader( ReferencePed, ifpName, anim.Name, true ) );
		}
	}

	void RegisterSounds( Action<ResourceType, string, ResourceLoader> add )
	{
		if ( Sfx is null ) return;
		foreach ( var bank in Sfx.Banks )
			foreach ( var sound in bank.Sounds )
				add( ResourceType.Sound, SoundPath( sound ), new SfxSoundLoader( sound ) );
	}

	static bool IsFemale( string model, IdeFile.ModelDef def )
	{
		var type = def.PedType?.ToUpperInvariant();
		if ( type is "CIVFEMALE" or "PROSTITUTE" ) return true;
		if ( type is "CIVMALE" ) return false;
		// Civilian model names spell out ethnicity, then gender: bfori, wfyst, hfyri, ...
		var m = model.ToLowerInvariant();
		return m.Length >= 3 && "bwhoav".Contains( m[0] ) && m[1] == 'f' && char.IsLetter( m[2] );
	}

	/// <summary>Idle / walk / run / sprint clip names for a ped from its anim group, checked against the files.</summary>
	PedMoves MoveNames( IdeFile.ModelDef def )
	{
		(string, string) Pick( AnimGroupFile.Group group, string name, string fallback )
		{
			if ( group is not null && name is not null && GetIfp( group.Ifp )?.Find( name ) is not null )
				return (group.Ifp.ToLowerInvariant(), name);
			return ("ped", fallback);
		}

		AnimGroupFile.Group g = null;
		if ( def.AnimGroup is not null ) _animGroups.TryGetValue( def.AnimGroup, out g );

		return new PedMoves(
			Pick( g, g?.Idle, "IDLE_stance" ),
			Pick( g, g?.Walk, "WALK_civi" ),
			Pick( g, g?.Run, "run_civi" ),
			Pick( g, g?.Sprint, "sprint_civi" ),
			0, 0, 0 );
	}

	// ---------------------------------------------------------------- content access used by the loaders

	internal bool TryGetContent( string fileName, out ContentRef source ) => _content.TryGetValue( fileName, out source );

	internal byte[] Read( ContentRef source )
	{
		if ( source.Archive is not null ) return source.Archive.Read( source.Entry );
		return _fs.ReadAllBytes( source.LoosePath ).ToArray();
	}

	internal IfpFile GetIfp( string name ) => _ifps.GetOrAdd( name, n => new Lazy<IfpFile>( () =>
	{
		if ( !_ifpSources.TryGetValue( n, out var source ) ) return null;
		try { return IfpFile.Parse( Read( source ) ); }
		catch ( Exception e )
		{
			Log.Warning( $"[gtasa] Bad ifp {n}: {e.Message}" );
			return null;
		}
	} ) ).Value;

	internal PedRig GetRig( string model ) => _rigs.GetOrAdd( model, m => new Lazy<PedRig>( () =>
	{
		var file = m.Equals( PlayerModel, StringComparison.OrdinalIgnoreCase ) ? PlayerModelLoader.SkeletonModel : m;
		if ( !_content.TryGetValue( $"{file}.dff", out var source ) ) return null;
		try { return PedRig.From( DffFile.Parse( Read( source ) ) ); }
		catch ( Exception e )
		{
			Log.Warning( $"[gtasa] No skeleton for {m}: {e.Message}" );
			return null;
		}
	} ) ).Value;

	/// <summary>A ped's locomotion clips with their measured ground speeds (inches per second).</summary>
	internal PedMoves MovesFor( string model ) => _moves.GetOrAdd( model, m => new Lazy<PedMoves>( () =>
	{
		var names = _moveNames.TryGetValue( m, out var n ) ? n
			: new PedMoves( ("ped", "IDLE_stance"), ("ped", "WALK_civi"), ("ped", "run_civi"), ("ped", "sprint_civi"), 0, 0, 0 );

		float Speed( (string Ifp, string Anim) a, float fallback )
		{
			var anim = GetIfp( a.Ifp )?.Find( a.Anim );
			var s = anim is null ? 0 : AnimSampler.GroundSpeed( anim );
			return s > 5 ? s : fallback;
		}

		var walk = Speed( names.Walk, 55 );
		var run = MathF.Max( Speed( names.Run, 150 ), walk + 20 );
		var sprint = MathF.Max( Speed( names.Sprint, 230 ), run + 20 );
		return names with { WalkSpeed = walk, RunSpeed = run, SprintSpeed = sprint };
	} ) ).Value;

	internal TxdFile GetTxd( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return null;

		return _txds.GetOrAdd( name, n => new Lazy<TxdFile>( () =>
		{
			if ( !_content.TryGetValue( $"{n}.txd", out var src ) ) return null;
			try { return TxdFile.Parse( Read( src ) ); }
			catch ( Exception e )
			{
				Log.Warning( $"[gtasa] Bad txd {n}: {e.Message}" );
				return null;
			}
		} ) ).Value;
	}

	/// <summary>
	/// Find a texture by walking the txd, its "txdp" parents, then the shared fallbacks the game uses.
	/// </summary>
	internal GtaTexture FindTexture( string txd, string texture, bool vehicle )
	{
		if ( string.IsNullOrEmpty( texture ) ) return null;

		var chain = new List<string>();
		for ( var t = txd; t is not null && chain.Count < 8 && !chain.Contains( t, StringComparer.OrdinalIgnoreCase ); _txdParents.TryGetValue( t, out t ) )
			chain.Add( t );
		if ( vehicle ) chain.Add( "vehicle" );

		foreach ( var name in chain )
		{
			var tex = GetTxd( name )?.Find( texture );
			if ( tex is null ) continue;

			return _textures.GetOrAdd( $"{name}/{tex.Name}", _ => new Lazy<GtaTexture>( () => GtaTexture.Create( tex ) ) ).Value;
		}

		return null;
	}

	internal Material GetMaterial( string key, Func<Material> create )
		=> _materials.GetOrAdd( key, _ => new Lazy<Material>( create ) ).Value;

	internal ColModel GetCollision( string model ) =>
		_collisions.Value.TryGetValue( model, out var col ) && !col.IsEmpty ? col : null;

	Dictionary<string, ColModel> LoadCollisions()
	{
		var result = new Dictionary<string, ColModel>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, source) in _content )
		{
			if ( !name.EndsWith( ".col", StringComparison.OrdinalIgnoreCase ) ) continue;
			try
			{
				foreach ( var col in ColModel.ReadAll( Read( source ) ) )
					result.TryAdd( col.Name, col );
			}
			catch ( Exception e )
			{
				Log.Warning( $"[gtasa] Bad collision file {name}: {e.Message}" );
			}
		}
		return result;
	}

	internal List<RwVec3[]> WaterPolygons() => _water.Value;

	/// <summary>
	/// Every placed object outside interiors, with its definition. Low-detail stand-ins are left out.
	/// <paramref name="region"/> is a folder under data/maps (la, sf, vegas, country), or null for all.
	/// </summary>
	internal List<(IplInstance Inst, IdeFile.ModelDef Def)> Placements( string region ) =>
		Placements( region, interior => interior == 0 || interior == 13 );

	Dictionary<int, List<(IplInstance Inst, IdeFile.ModelDef Def)>> _interiors;

	/// <summary>The objects of one of the game's interiors (1 to 18: shops, houses, the police stations, ...).</summary>
	internal List<(IplInstance Inst, IdeFile.ModelDef Def)> InteriorPlacements( int interior )
	{
		_interiors ??= Placements( null, i => i != 0 && i != 13 )
			.GroupBy( p => p.Inst.Interior & 0xFF ).ToDictionary( g => g.Key, g => g.ToList() );
		return _interiors.TryGetValue( interior, out var list ) ? list : new();
	}

	List<EnexFile.Marker> _enex;

	/// <summary>The game's entrances and exits (the "enex" lines of the .ipl files): doors between the streets and interiors.</summary>
	internal List<EnexFile.Marker> Entrances
	{
		get
		{
			if ( _enex is not null ) return _enex;
			_enex = new();
			foreach ( var (rel, actual) in _files )
			{
				if ( !rel.StartsWith( "data/maps/", StringComparison.OrdinalIgnoreCase ) || !rel.EndsWith( ".ipl", StringComparison.OrdinalIgnoreCase ) ) continue;
				try { _enex.AddRange( EnexFile.Parse( ReadText( actual ) ) ); }
				catch ( Exception e ) { Log.Warning( $"[gtasa] {rel}: {e.Message}" ); }
			}
			return _enex;
		}
	}

	List<(IplInstance Inst, IdeFile.ModelDef Def)> Placements( string region, Func<int, bool> interiors )
	{
		// Text placement files, by area name (e.g. "lae"), with their region.
		var texts = new Dictionary<string, (string Region, List<IplInstance> Insts)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (rel, actual) in _files )
		{
			if ( !rel.StartsWith( "data/maps/", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( !rel.EndsWith( ".ipl", StringComparison.OrdinalIgnoreCase ) ) continue;

			var parts = rel.Split( '/' );
			var fileRegion = parts.Length > 3 ? parts[2].ToLowerInvariant() : "generic";
			texts[System.IO.Path.GetFileNameWithoutExtension( rel )] = (fileRegion, IplFile.ParseText( ReadText( actual ) ));
		}

		// Binary stream files inside the archives belong to the text file named before "_stream".
		var streams = new List<(string Area, List<IplInstance> Insts)>();
		foreach ( var (name, source) in _content )
		{
			if ( !name.EndsWith( ".ipl", StringComparison.OrdinalIgnoreCase ) ) continue;
			var stem = System.IO.Path.GetFileNameWithoutExtension( name );
			var cut = stem.IndexOf( "_stream", StringComparison.OrdinalIgnoreCase );
			if ( cut <= 0 ) continue;
			streams.Add( (stem[..cut], IplFile.ParseBinary( Read( source ) )) );
		}

		// An instance is a LOD when another instance points at it.
		var lods = new HashSet<(string, int)>();
		foreach ( var (area, (_, insts)) in texts )
			foreach ( var i in insts ) if ( i.Lod >= 0 ) lods.Add( (area.ToLowerInvariant(), i.Lod) );
		foreach ( var (area, insts) in streams )
			foreach ( var i in insts ) if ( i.Lod >= 0 ) lods.Add( (area.ToLowerInvariant(), i.Lod) );

		var result = new List<(IplInstance, IdeFile.ModelDef)>();

		void Take( IplInstance inst, string fileRegion )
		{
			if ( region is not null && fileRegion != region ) return;
			// Only the low byte is the interior; the bits above it are flags (1024 marks a lot of the terrain).
			if ( !interiors( inst.Interior & 0xFF ) ) return;

			IdeFile.ModelDef def = null;
			if ( inst.Model is not null ) _models.TryGetValue( inst.Model, out def );
			if ( def is null ) _modelsById.TryGetValue( inst.Id, out def );
			if ( def is null || def.Model.StartsWith( "lod", StringComparison.OrdinalIgnoreCase ) ) return;

			result.Add( (inst, def) );
		}

		foreach ( var (area, (fileRegion, insts)) in texts )
		{
			var key = area.ToLowerInvariant();
			for ( var i = 0; i < insts.Count; i++ )
				if ( !lods.Contains( (key, i) ) ) Take( insts[i], fileRegion );
		}

		foreach ( var (area, insts) in streams )
		{
			var fileRegion = texts.TryGetValue( area, out var t ) ? t.Region : "generic";
			foreach ( var inst in insts ) Take( inst, fileRegion );
		}

		return result;
	}
}

/// <summary>Where a file's bytes live: an entry in an .img archive or a loose file on disk.</summary>
internal readonly record struct ContentRef( ImgArchive Archive, ImgArchive.Entry Entry, string LoosePath );

/// <summary>A decoded texture plus what its alpha channel looks like, which decides the blend mode.</summary>
internal sealed class GtaTexture
{
	public Texture Texture;
	public AlphaKind Alpha;

	public enum AlphaKind { Opaque, Cutout, Blended }

	public static GtaTexture Create( TxdTexture tex )
	{
		var rgba = tex.DecodeRgba();

		int transparent = 0, soft = 0;
		for ( var i = 3; i < rgba.Length; i += 4 )
		{
			var a = rgba[i];
			if ( a == 255 ) continue;
			transparent++;
			if ( a > 8 && a < 247 ) soft++;
		}

		var kind = transparent == 0 ? AlphaKind.Opaque
			: soft > transparent / 4 ? AlphaKind.Blended
			: AlphaKind.Cutout;

		var texture = Texture.Create( tex.Width, tex.Height )
			.WithData( rgba )
			.WithMips()
			.Finish();

		return new GtaTexture { Texture = texture, Alpha = kind };
	}
}
