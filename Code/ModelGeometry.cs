using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// A .dff turned into drawable pieces in GTA space: one piece per atomic and material, with frame
/// transforms applied, materials resolved, and optional skinning. Shared by the model loader and the map.
/// </summary>
internal sealed class ModelGeometry
{
	public sealed class Piece
	{
		public Material Material;
		public RwVec3[] Positions;
		public RwVec3[] Normals;
		public Vector2[] UVs;
		public Color32[] Colors;
		/// <summary>Prelight at night (map objects), or null.</summary>
		public Color32[] NightColors;
		public List<int> Indices = new();

		/// <summary>Skinning order bone indices and weights (four per vertex), or null.</summary>
		public Color32[] BlendIndices;
		public Color32[] BlendWeights;

		public int VertexCount => Positions.Length;
	}

	public List<Piece> Pieces { get; } = new();
	public PedRig Rig { get; private set; }

	/// <summary>
	/// Car panels that come in an intact and a damaged version (bonnet_ok / bonnet_dam, ...), by panel name, with the
	/// atomic for each.
	/// </summary>
	internal static Dictionary<string, (RwAtomic Ok, RwAtomic Damaged)> Panels( DffFile dff )
	{
		var ok = new Dictionary<string, RwAtomic>( StringComparer.OrdinalIgnoreCase );
		var dam = new Dictionary<string, RwAtomic>( StringComparer.OrdinalIgnoreCase );
		foreach ( var atomic in dff.Atomics )
		{
			if ( atomic.Geometry < 0 || atomic.Geometry >= dff.Geometries.Count || atomic.Frame < 0 || atomic.Frame >= dff.Frames.Count ) continue;
			var name = dff.Frames[atomic.Frame].Name.ToLowerInvariant();
			if ( name.EndsWith( "_ok" ) ) ok[name[..^3]] = atomic;
			else if ( name.EndsWith( "_dam" ) ) dam[name[..^4]] = atomic;
		}
		return ok.Keys.Where( dam.ContainsKey ).ToDictionary( k => k, k => (ok[k], dam[k]), StringComparer.OrdinalIgnoreCase );
	}

	/// <summary>Just the given atomics, in model space.</summary>
	internal static ModelGeometry FromAtomics( GtaSaMount host, DffFile dff, IEnumerable<RwAtomic> atomics, string txd, IdeFile.ModelDef def )
	{
		var result = new ModelGeometry();
		foreach ( var a in atomics )
			result.AddGeometry( host, dff.Geometries[a.Geometry], dff.Frames[a.Frame].World, txd, def, def?.Kind == "vehicles", false );
		return result;
	}

	public static ModelGeometry Build( GtaSaMount host, DffFile dff, string txd, IdeFile.ModelDef def, VehiclePart part = VehiclePart.All, ISet<string> without = null, string frame = null )
	{
		var result = new ModelGeometry();
		var vehicle = def?.Kind == "vehicles";
		var rig = PedRig.From( dff );

		var parts = part switch
		{
			VehiclePart.Body => VisibleParts( dff, vehicle, wheels: false ).Where( x => !Spinners.Is( x.Item3 ) && (without is null || !without.Contains( x.Item3 )) ).Select( x => (x.Item1, x.Item2) ),
			// One rotor or propeller, turned as on the aircraft but centred on its hub, which is where it spins.
			VehiclePart.Spinner => VisibleParts( dff, vehicle, wheels: false ).Where( x => x.Item3 == frame ).Select( x => (x.Item1, x.Item2 with { Pos = default }) ),
			VehiclePart.Wheel => WheelPart( dff ),
			VehiclePart.Flash => FlashPart( dff ),
			_ => VisibleParts( dff, vehicle, wheels: true ).Select( x => (x.Item1, x.Item2) ),
		};

		foreach ( var (geometry, world) in parts )
		{
			var skinned = rig is not null && geometry.SkinIndices is not null;
			result.AddGeometry( host, geometry, world, txd, def, vehicle, skinned );
			if ( skinned ) result.Rig = rig;
		}

		return result;
	}

	/// <summary>
	/// Atomics to draw, with their world matrices. Damaged and low-detail vehicle parts are hidden,
	/// and the single wheel a car ships with is copied onto every wheel dummy, like the game does.
	/// </summary>
	/// <summary>The car's own wheel, centred on its axle, or nothing when the car has none.</summary>
	static IEnumerable<(RwGeometry, RwMatrix)> WheelPart( DffFile dff )
	{
		foreach ( var atomic in dff.Atomics )
		{
			if ( atomic.Geometry < 0 || atomic.Geometry >= dff.Geometries.Count ) continue;
			if ( atomic.Frame < 0 || atomic.Frame >= dff.Frames.Count ) continue;
			var name = dff.Frames[atomic.Frame].Name.ToLowerInvariant();
			// Cars name it "wheel"; separate wheel models (wheel_sr1, ...) carry one atomic and no "_vlo" part.
			if ( name == "wheel" || (dff.Atomics.Count == 1 && !name.EndsWith( "_vlo" )) || name.StartsWith( "wheel_" ) && name.EndsWith( "_l0" ) )
			{
				yield return (dff.Geometries[atomic.Geometry], RwMatrix.Identity);
				yield break;
			}
		}
	}

	const string FlashFrame = "gunflash";

	/// <summary>A gun's muzzle flash, where it sits on the gun.</summary>
	static IEnumerable<(RwGeometry, RwMatrix)> FlashPart( DffFile dff )
	{
		foreach ( var atomic in dff.Atomics )
		{
			if ( atomic.Geometry < 0 || atomic.Geometry >= dff.Geometries.Count ) continue;
			if ( atomic.Frame < 0 || atomic.Frame >= dff.Frames.Count ) continue;
			if ( dff.Frames[atomic.Frame].Name.Equals( FlashFrame, StringComparison.OrdinalIgnoreCase ) )
				yield return (dff.Geometries[atomic.Geometry], dff.Frames[atomic.Frame].World);
		}
	}

	static IEnumerable<(RwGeometry, RwMatrix, string)> VisibleParts( DffFile dff, bool vehicle, bool wheels )
	{
		RwAtomic? wheel = null;

		foreach ( var atomic in dff.Atomics )
		{
			if ( atomic.Geometry < 0 || atomic.Geometry >= dff.Geometries.Count ) continue;
			if ( atomic.Frame < 0 || atomic.Frame >= dff.Frames.Count ) continue;

			var name = dff.Frames[atomic.Frame].Name.ToLowerInvariant();
			if ( name.EndsWith( "_dam" ) || name.EndsWith( "_vlo" ) || name == FlashFrame ) continue;

			if ( vehicle && name == "wheel" )
			{
				wheel = atomic;
				if ( !wheels ) continue;
			}

			yield return (dff.Geometries[atomic.Geometry], dff.Frames[atomic.Frame].World, name);
		}

		if ( !wheels || wheel is not { } w ) yield break;

		var wheelFrame = dff.Frames[w.Frame];
		var owner = wheelFrame.Parent;
		var geometry = dff.Geometries[w.Geometry];

		for ( var i = 0; i < dff.Frames.Count; i++ )
		{
			var frame = dff.Frames[i];
			var n = frame.Name.ToLowerInvariant();
			if ( i == owner || !n.StartsWith( "wheel_" ) || !n.EndsWith( "_dummy" ) ) continue;
			if ( dff.Atomics.Any( a => a.Frame >= 0 && a.Frame < dff.Frames.Count && dff.Frames[a.Frame].Parent == i ) ) continue;

			var world = frame.World;
			if ( world.Pos.X < 0 ) world = world.Then( RwMatrix.FlipZ );
			yield return (geometry, world.Then( wheelFrame.Local ), "wheel");
		}
	}

	internal void AddGeometry( GtaSaMount host, RwGeometry g, RwMatrix world, string txd, IdeFile.ModelDef def, bool vehicle, bool skinned )
	{
		if ( g.VertexCount == 0 || g.Triangles.Count == 0 ) return;

		var positions = new RwVec3[g.VertexCount];
		for ( var i = 0; i < positions.Length; i++ ) positions[i] = world.TransformPoint( g.Positions[i] );

		var normals = new RwVec3[g.VertexCount];
		if ( g.Normals is not null )
		{
			for ( var i = 0; i < normals.Length; i++ ) normals[i] = world.TransformDir( g.Normals[i] ).Normalized();
		}
		else
		{
			// Most map objects have no normals: build smooth ones from the faces.
			foreach ( var t in g.Triangles )
			{
				if ( !Valid( t, positions.Length ) ) continue;
				var n = RwVec3.Cross( positions[t.B] - positions[t.A], positions[t.C] - positions[t.A] );
				normals[t.A] += n; normals[t.B] += n; normals[t.C] += n;
			}
			for ( var i = 0; i < normals.Length; i++ ) normals[i] = normals[i].Normalized();
		}

		var doubleSided = def?.DoubleSided ?? false;

		foreach ( var group in g.Triangles.Where( t => Valid( t, positions.Length ) ).GroupBy( t => t.Material ) )
		{
			var rwMaterial = group.Key >= 0 && group.Key < g.Materials.Count ? g.Materials[group.Key] : null;
			var material = GtaMaterials.For( host, rwMaterial, txd, def, vehicle );
			if ( material is null ) continue;

			var remap = new Dictionary<int, int>();
			var used = new List<int>();
			var piece = new Piece { Material = material };

			int Use( int index )
			{
				if ( remap.TryGetValue( index, out var existing ) ) return existing;
				remap[index] = used.Count;
				used.Add( index );
				return used.Count - 1;
			}

			foreach ( var t in group )
			{
				int a = Use( t.A ), b = Use( t.B ), c = Use( t.C );

				// RenderWare triangles are counter-clockwise, like s&box.
				piece.Indices.Add( a ); piece.Indices.Add( b ); piece.Indices.Add( c );
				if ( doubleSided )
				{
					piece.Indices.Add( a ); piece.Indices.Add( c ); piece.Indices.Add( b );
				}
			}

			piece.Positions = used.Select( i => positions[i] ).ToArray();
			piece.Normals = used.Select( i => normals[i] ).ToArray();
			piece.UVs = used.Select( i => g.UVs is null ? Vector2.Zero : new Vector2( g.UVs[i * 2], g.UVs[i * 2 + 1] ) ).ToArray();
			piece.Colors = used.Select( i => g.Colors is null
				? new Color32( 255, 255, 255, 255 )
				: new Color32( g.Colors[i * 4], g.Colors[i * 4 + 1], g.Colors[i * 4 + 2], g.Colors[i * 4 + 3] ) ).ToArray();
			if ( g.NightColors is { } night )
				piece.NightColors = used.Select( i => new Color32( night[i * 4], night[i * 4 + 1], night[i * 4 + 2], night[i * 4 + 3] ) ).ToArray();

			if ( skinned )
			{
				piece.BlendIndices = new Color32[used.Count];
				piece.BlendWeights = new Color32[used.Count];
				for ( var v = 0; v < used.Count; v++ )
				{
					var src = used[v] * 4;
					piece.BlendIndices[v] = new Color32( g.SkinIndices[src], g.SkinIndices[src + 1], g.SkinIndices[src + 2], g.SkinIndices[src + 3] );
					piece.BlendWeights[v] = PackWeights( g.SkinWeights.AsSpan( src, 4 ) );
				}
			}

			Pieces.Add( piece );
		}
	}

	/// <summary>Four float weights to bytes that add up to exactly 255.</summary>
	static Color32 PackWeights( ReadOnlySpan<float> w )
	{
		var sum = w[0] + w[1] + w[2] + w[3];
		if ( sum <= 1e-6f ) return new Color32( 255, 0, 0, 0 );

		var b1 = (byte)MathF.Round( w[1] / sum * 255f );
		var b2 = (byte)MathF.Round( w[2] / sum * 255f );
		var b3 = (byte)MathF.Round( w[3] / sum * 255f );
		var b0 = (byte)Math.Clamp( 255 - b1 - b2 - b3, 0, 255 );
		return new Color32( b0, b1, b2, b3 );
	}

	static bool Valid( RwTriangle t, int count ) =>
		t.A < count && t.B < count && t.C < count && t.A != t.B && t.B != t.C && t.A != t.C;

	public static Vector4 TangentFor( Vector3 normal )
	{
		var axis = MathF.Abs( normal.z ) < 0.9f ? Vector3.Up : Vector3.Forward;
		var tangent = Vector3.Cross( axis, normal ).Normal;
		return new Vector4( tangent, 1 );
	}
}

/// <summary>Materials for RenderWare materials, cached on the mount so the map and models share them.</summary>
/// <summary>Which part of a vehicle .dff to build: everything, the body without wheels, or one wheel.</summary>
/// <summary>Which part of a .dff to build. Flash is a gun's muzzle flash, which the game shows only while firing.</summary>
internal enum VehiclePart { All, Body, Wheel, Flash, Spinner }

/// <summary>Rotor and propeller frames: drawn as their own models so they can turn (static_* slow, moving_* the blur).</summary>
internal static class Spinners
{
	public static readonly string[] Frames = ["static_rotor", "moving_rotor", "static_rotor2", "moving_rotor2", "static_prop", "moving_prop", "static_prop2", "moving_prop2"];
	public static bool Is( string frame ) => Array.IndexOf( Frames, frame ) >= 0 || Array.IndexOf( BikeWheels, frame ) >= 0;
	/// <summary>A bike's wheels are parts of its body; drawn on their own they can roll.</summary>
	public static readonly string[] BikeWheels = ["wheel_front", "wheel_rear"];
}

internal static class GtaMaterials
{
	public static Material For( GtaSaMount host, RwMaterial m, string txd, IdeFile.ModelDef def, bool vehicle )
	{
		m ??= new RwMaterial { R = 255, G = 255, B = 255, A = 255 };

		var texture = host.FindTexture( txd, m.Texture, vehicle );
		var (tint, roughness) = Tint( m, vehicle );
		var prelight = def?.Kind == "objects" ? 0.6f : 0f;

		// Head and tail lamps are marked too: each car lights its own (see GtaCarLights).
		var lamp = !vehicle ? 0 : (m.R, m.G, m.B) switch { (255, 175, 0) or (0, 255, 200) => 1, (185, 255, 0) or (255, 60, 0) => 2, _ => 0 };
		var key = $"{txd}/{m.Texture}/{tint.r:0.00},{tint.g:0.00},{tint.b:0.00},{tint.a:0.00}/{roughness:0.00}/{prelight:0.0}/{lamp}";
		return host.GetMaterial( key, () =>
		{
			// The paint placeholders are marked in the name, so each car can paint its own copies (see GtaCarPaint).
			var paint = !vehicle ? "" : (m.R, m.G, m.B) switch { (60, 255, 0) => "paint1_", (255, 0, 175) => "paint2_", _ => lamp == 1 ? "headlamp_" : lamp == 2 ? "taillamp_" : "" };
			var name = $"gtasa/materials/{txd}/{m.Texture ?? "untextured"}_{paint}{Stable( key ):x8}.vmat";
			var material = Material.Create( name, "shaders/gtasa.shader" );
			if ( material is null ) return null;

			material.Set( "Color", texture?.Texture ?? Texture.White );
			material.Set( "g_vGtaTint", new Vector4( tint.r, tint.g, tint.b, tint.a ) );
			material.Set( "g_flGtaRoughness", roughness );
			material.Set( "g_flGtaPrelight", prelight );
			material.Set( "g_flGtaLamp", lamp );

			if ( tint.a < 0.99f || texture?.Alpha == GtaTexture.AlphaKind.Blended )
				material.SetFeature( "F_TRANSLUCENT", 1 );

			return material;
		} );
	}

	/// <summary>Water surface: a flat tinted, blended material.</summary>
	public static Material Water( GtaSaMount host ) => host.GetMaterial( "__water", () =>
	{
		var material = Material.Create( "gtasa/materials/water.vmat", "shaders/gtasa.shader" );
		if ( material is null ) return null;
		material.Set( "Color", host.FindTexture( "particle", "waterclear256", false )?.Texture ?? Texture.White );
		material.Set( "g_vGtaTint", new Vector4( 0.35f, 0.55f, 0.6f, 0.75f ) );
		material.Set( "g_flGtaRoughness", 0.1f );
		material.Set( "g_flGtaPrelight", 0f );
		material.SetFeature( "F_TRANSLUCENT", 1 );
		return material;
	} );

	/// <summary>FNV-1a, so generated names stay the same between sessions (string.GetHashCode does not).</summary>
	static uint Stable( string s )
	{
		var h = 2166136261u;
		foreach ( var c in s ) { h ^= c; h *= 16777619u; }
		return h;
	}

	/// <summary>
	/// Vehicles paint their bodies with placeholder material colours that the game swaps for
	/// the car's paint job and light colours at runtime. Give them sensible defaults here.
	/// </summary>
	static (Color tint, float roughness) Tint( RwMaterial m, bool vehicle )
	{
		var original = new Color( m.R / 255f, m.G / 255f, m.B / 255f, m.A / 255f );
		if ( !vehicle ) return (original, 0.85f);

		var alpha = m.A / 255f;
		return (m.R, m.G, m.B) switch
		{
			(60, 255, 0) => (new Color( 0.55f, 0.04f, 0.04f, alpha ), 0.3f),    // primary paint
			(255, 0, 175) => (new Color( 0.85f, 0.85f, 0.85f, alpha ), 0.3f),   // secondary paint
			(0, 255, 255) or (255, 0, 255) => (new Color( 0.6f, 0.6f, 0.6f, alpha ), 0.35f),
			(255, 175, 0) or (0, 255, 200) => (new Color( 1f, 1f, 0.95f, alpha ), 0.2f), // headlights
			(185, 255, 0) or (255, 60, 0) => (new Color( 0.9f, 0.08f, 0.05f, alpha ), 0.2f), // tail lights
			_ => (original, 0.6f),
		};
	}
}
