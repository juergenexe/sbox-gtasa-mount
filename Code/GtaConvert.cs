using GtaSa.Formats;

namespace GtaSa;

/// <summary>
/// The one place GTA space becomes s&amp;box space.
/// GTA: metres, X right, Y forward, Z up. s&amp;box: inches, X forward, Y left, Z up.
/// The axis change is a pure rotation (-90 degrees around Z), so handedness and triangle winding are kept.
/// </summary>
internal static class GtaConvert
{
	public const float Scale = 39.3701f;

	public static Vector3 Position( RwVec3 v ) => new( v.Y * Scale, -v.X * Scale, v.Z * Scale );

	public static Vector3 Direction( RwVec3 v ) => new Vector3( v.Y, -v.X, v.Z ).Normal;

	/// <summary>A quaternion's vector part turns like any other vector; w is unchanged.</summary>
	public static Rotation Rotation( RwQuat q ) => new( q.Y, -q.X, q.Z, q.W );

	public static Transform Transform( RwVec3 position, RwQuat rotation ) => new( Position( position ), Rotation( rotation ) );

	/// <summary>s&amp;box position back to GTA metres.</summary>
	public static RwVec3 ToGta( Vector3 v ) => new( -v.y / Scale, v.x / Scale, v.z / Scale );
}
