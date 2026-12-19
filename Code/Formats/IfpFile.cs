using System.Text;

namespace GtaSa.Formats;

/// <summary>
/// Animation package (.ifp). San Andreas uses "ANP3"; GTA III / Vice City style "ANPK" is read too,
/// since a few San Andreas mods still ship it.
///
/// ANP3:
///   char[4] "ANP3", uint32 size, char[24] package name, uint32 animation count
///   per animation: char[24] name, uint32 object count, uint32 frame data size, uint32 unknown
///     per object: char[24] name, uint32 frame type (3 = rotation, 4 = rotation + translation),
///                 uint32 frame count, int32 bone id
///       per frame: int16 qx, qy, qz, qw (/4096), int16 time (/60 s), [int16 tx, ty, tz (/1024)]
///
/// Rotations are local to the parent bone; translations are local positions in metres.
/// </summary>
public sealed class IfpFile
{
	public string Name { get; private set; }
	public List<IfpAnimation> Animations { get; } = new();

	public IfpAnimation Find( string name )
	{
		foreach ( var a in Animations )
			if ( a.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) return a;
		return null;
	}

	public static IfpFile Parse( byte[] data )
	{
		if ( data.Length < 8 ) throw new InvalidDataException( "ifp too small" );
		var magic = Encoding.ASCII.GetString( data, 0, 4 );

		return magic switch
		{
			"ANP3" => ParseAnp3( data ),
			"ANPK" => ParseAnpk( data ),
			_ => throw new InvalidDataException( $"Unknown ifp format '{magic}'" ),
		};
	}

	static IfpFile ParseAnp3( byte[] data )
	{
		var r = new Cursor( data, 4 );
		r.U32(); // size
		var ifp = new IfpFile { Name = r.Str( 24 ) };
		var count = r.I32();

		for ( var a = 0; a < count && r.Remaining > 36; a++ )
		{
			var anim = new IfpAnimation { Name = r.Str( 24 ) };
			var objects = r.I32();
			r.U32(); // frame data size
			r.U32(); // unknown, 1

			for ( var o = 0; o < objects; o++ )
			{
				var track = new IfpTrack { Name = r.Str( 24 ) };
				var type = r.I32();
				var frames = r.I32();
				track.BoneId = r.I32();

				var hasTranslation = type == 4;
				track.Keys = new IfpKey[frames];
				for ( var f = 0; f < frames; f++ )
				{
					var qx = r.S16() / 4096f;
					var qy = r.S16() / 4096f;
					var qz = r.S16() / 4096f;
					var qw = r.S16() / 4096f;
					var time = r.S16() / 60f;
					RwVec3? t = null;
					if ( hasTranslation ) t = new RwVec3( r.S16() / 1024f, r.S16() / 1024f, r.S16() / 1024f );
					track.Keys[f] = new IfpKey( new RwQuat( qx, qy, qz, qw ), t, time );
				}

				anim.Tracks.Add( track );
			}

			ifp.Animations.Add( anim );
		}

		return ifp;
	}

	/// <summary>
	/// Old chunked format: INFO / NAME / DGAN / CPAN / ANIM / KFRM sections, float keyframes.
	/// KR00 = rotation, KRT0 = rotation + translation, KRTS = + scale.
	/// </summary>
	static IfpFile ParseAnpk( byte[] data )
	{
		var r = new Cursor( data, 8 );
		var ifp = new IfpFile();

		// INFO: int32 count, name
		r.Expect( "INFO" );
		var infoSize = r.I32();
		var infoEnd = r.Pos + infoSize;
		var count = r.I32();
		ifp.Name = r.Str( infoEnd - r.Pos );
		r.Pos = Align( infoEnd );

		for ( var a = 0; a < count && r.Remaining > 8; a++ )
		{
			r.Expect( "NAME" );
			var nameSize = r.I32();
			var anim = new IfpAnimation { Name = r.Str( nameSize ) };
			r.Pos = Align( r.Pos );

			r.Expect( "DGAN" );
			r.I32();
			r.Expect( "INFO" );
			var dganInfo = r.I32();
			var objects = r.I32();
			r.Pos = Align( r.Pos + dganInfo - 4 );

			for ( var o = 0; o < objects; o++ )
			{
				r.Expect( "CPAN" );
				r.I32();
				r.Expect( "ANIM" );
				var animSize = r.I32();
				var animEnd = r.Pos + animSize;
				var track = new IfpTrack { Name = r.Str( 28 ) };
				var frames = r.I32();
				r.I32(); // unknown
				r.I32(); // next sibling
				r.I32(); // previous sibling
				track.BoneId = animSize >= 48 ? r.I32() : -1;
				r.Pos = Align( animEnd );

				var kind = Encoding.ASCII.GetString( data, r.Pos, 4 );
				r.Pos += 4;
				var kfrmSize = r.I32();
				var kfrmEnd = r.Pos + kfrmSize;

				track.Keys = new IfpKey[frames];
				for ( var f = 0; f < frames && r.Pos < kfrmEnd; f++ )
				{
					// Old files store the conjugate rotation.
					var q = new RwQuat( -r.F32(), -r.F32(), -r.F32(), r.F32() );
					RwVec3? t = null;
					if ( kind is "KRT0" or "KRTS" ) t = new RwVec3( r.F32(), r.F32(), r.F32() );
					if ( kind == "KRTS" ) r.Pos += 12;
					var time = r.F32();
					track.Keys[f] = new IfpKey( q, t, time );
				}

				r.Pos = Align( kfrmEnd );
				anim.Tracks.Add( track );
			}

			ifp.Animations.Add( anim );
		}

		return ifp;
	}

	static int Align( int pos ) => (pos + 3) & ~3;

	/// <summary>Bounds-checked little-endian reader.</summary>
	sealed class Cursor( byte[] data, int start )
	{
		public int Pos = start;
		public int Remaining => data.Length - Pos;

		void Need( int n )
		{
			if ( Pos + n > data.Length ) throw new InvalidDataException( "Truncated ifp" );
		}

		public int I32() { Need( 4 ); var v = BitConverter.ToInt32( data, Pos ); Pos += 4; return v; }
		public uint U32() { Need( 4 ); var v = BitConverter.ToUInt32( data, Pos ); Pos += 4; return v; }
		public short S16() { Need( 2 ); var v = BitConverter.ToInt16( data, Pos ); Pos += 2; return v; }
		public float F32() { Need( 4 ); var v = BitConverter.ToSingle( data, Pos ); Pos += 4; return v; }

		public string Str( int length )
		{
			Need( length );
			var span = data.AsSpan( Pos, length );
			var end = span.IndexOf( (byte)0 );
			if ( end < 0 ) end = length;
			Pos += length;
			return Encoding.ASCII.GetString( span[..end] ).Trim();
		}

		public void Expect( string tag )
		{
			Need( 4 );
			var found = Encoding.ASCII.GetString( data, Pos, 4 );
			if ( found != tag ) throw new InvalidDataException( $"Expected {tag}, found {found}" );
			Pos += 4;
		}
	}
}

public sealed class IfpAnimation
{
	public string Name;
	public List<IfpTrack> Tracks { get; } = new();

	public float Duration
	{
		get
		{
			var d = 0f;
			foreach ( var t in Tracks )
				if ( t.Keys.Length > 0 ) d = MathF.Max( d, t.Keys[^1].Time );
			return d;
		}
	}
}

public sealed class IfpTrack
{
	public string Name;
	public int BoneId = -1;
	public IfpKey[] Keys = [];

	public bool HasTranslation => Keys.Length > 0 && Keys[0].Translation is not null;

	/// <summary>Interpolated rotation and (optional) translation at a time in seconds.</summary>
	public (RwQuat Rotation, RwVec3? Translation) Sample( float time )
	{
		if ( Keys.Length == 0 ) return (RwQuat.Identity, null);
		if ( time <= Keys[0].Time || Keys.Length == 1 ) return (Keys[0].Rotation, Keys[0].Translation);
		if ( time >= Keys[^1].Time ) return (Keys[^1].Rotation, Keys[^1].Translation);

		var i = 1;
		while ( i < Keys.Length - 1 && Keys[i].Time < time ) i++;
		var a = Keys[i - 1];
		var b = Keys[i];
		var span = b.Time - a.Time;
		var f = span > 1e-6f ? (time - a.Time) / span : 0f;

		RwVec3? t = a.Translation is { } ta && b.Translation is { } tb ? ta + (tb - ta) * f : a.Translation;
		return (RwQuat.Slerp( a.Rotation, b.Rotation, f ), t);
	}
}

public readonly record struct IfpKey( RwQuat Rotation, RwVec3? Translation, float Time );

/// <summary>Quaternion in GTA space.</summary>
public readonly record struct RwQuat( float X, float Y, float Z, float W )
{
	public static readonly RwQuat Identity = new( 0, 0, 0, 1 );

	public RwQuat Conjugate => new( -X, -Y, -Z, W );

	/// <summary>Hamilton product: applying b, then a.</summary>
	public static RwQuat operator *( RwQuat a, RwQuat b ) => new(
		a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
		a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
		a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
		a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z );

	public RwQuat Normalized()
	{
		var l = MathF.Sqrt( X * X + Y * Y + Z * Z + W * W );
		return l > 1e-8f ? new RwQuat( X / l, Y / l, Z / l, W / l ) : Identity;
	}

	public static float Dot( RwQuat a, RwQuat b ) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

	/// <summary>Angle between two rotations, radians.</summary>
	public static float Angle( RwQuat a, RwQuat b ) => 2f * MathF.Acos( MathF.Min( 1f, MathF.Abs( Dot( a.Normalized(), b.Normalized() ) ) ) );

	public static RwQuat Slerp( RwQuat a, RwQuat b, float t )
	{
		var d = Dot( a, b );
		if ( d < 0 ) { b = new RwQuat( -b.X, -b.Y, -b.Z, -b.W ); d = -d; }
		if ( d > 0.9995f )
			return new RwQuat( a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t ).Normalized();

		var theta = MathF.Acos( d );
		var s = MathF.Sin( theta );
		var wa = MathF.Sin( (1 - t) * theta ) / s;
		var wb = MathF.Sin( t * theta ) / s;
		return new RwQuat( a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb );
	}

	/// <summary>Rotation part of a RenderWare frame matrix (columns right, up, at).</summary>
	public static RwQuat FromMatrix( RwMatrix m )
	{
		// Column-vector matrix with columns right, up, at.
		float m00 = m.Right.X, m01 = m.Up.X, m02 = m.At.X;
		float m10 = m.Right.Y, m11 = m.Up.Y, m12 = m.At.Y;
		float m20 = m.Right.Z, m21 = m.Up.Z, m22 = m.At.Z;

		var trace = m00 + m11 + m22;
		if ( trace > 0 )
		{
			var s = MathF.Sqrt( trace + 1f ) * 2f;
			return new RwQuat( (m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, 0.25f * s ).Normalized();
		}
		if ( m00 > m11 && m00 > m22 )
		{
			var s = MathF.Sqrt( 1f + m00 - m11 - m22 ) * 2f;
			return new RwQuat( 0.25f * s, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s ).Normalized();
		}
		if ( m11 > m22 )
		{
			var s = MathF.Sqrt( 1f + m11 - m00 - m22 ) * 2f;
			return new RwQuat( (m01 + m10) / s, 0.25f * s, (m12 + m21) / s, (m02 - m20) / s ).Normalized();
		}
		{
			var s = MathF.Sqrt( 1f + m22 - m00 - m11 ) * 2f;
			return new RwQuat( (m02 + m20) / s, (m12 + m21) / s, 0.25f * s, (m10 - m01) / s ).Normalized();
		}
	}

	/// <summary>Rotate a vector.</summary>
	public RwVec3 Rotate( RwVec3 v )
	{
		var u = new RwVec3( X, Y, Z );
		var t = RwVec3.Cross( u, v ) * 2f;
		return v + t * W + RwVec3.Cross( u, t );
	}

	public RwMatrix ToMatrix( RwVec3 position ) => new(
		Rotate( new RwVec3( 1, 0, 0 ) ),
		Rotate( new RwVec3( 0, 1, 0 ) ),
		Rotate( new RwVec3( 0, 0, 1 ) ),
		position );
}
