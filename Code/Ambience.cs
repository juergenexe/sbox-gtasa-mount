namespace GtaSa;

/// <summary>
/// The air outdoors: the game's own wind loop (GENRL bank 115 in the game's numbering, "wind", which is 114
/// counting from 0 like the rest of the mount), soft at street level and picking up high off the ground, so the
/// map is never dead quiet. Silent indoors.
///
/// The banks are checked against the game's SFX directory this time: 75 and 58, used before, are the loading
/// screen theme and an engine.
///
/// Console: gtasa_ambience 0 turns it off.
/// </summary>
[Title( "GTA Ambience" ), Category( "GTA San Andreas" ), Icon( "air" )]
public sealed class GtaAmbience : Component
{
	[ConVar( "gtasa_ambience", Saved = true, Help = "Play the game's outdoor wind (0 turns it off)." )]
	public static float Volume { get; set; } = 1;

	const int WindBank = 114, WindLoop = 0;

	SoundHandle wind;
	float height;

	protected override void OnUpdate()
	{
		if ( Scene.Camera is not { } camera ) return;
		var master = Math.Clamp( Volume, 0, 2 ) * (GtaInteriors.Current != 0 ? 0 : 1);

		if ( master > 0 && (!wind.IsValid() || wind.IsStopped) )
		{
			if ( SoundFile.Load( VehicleSoundBanks.Path( WindBank, WindLoop ) ) is { } file )
			{
				wind = Sound.PlayFile( file );
				if ( wind.IsValid() ) wind.Volume = 0;
			}
		}
		if ( !wind.IsValid() ) return;

		// Height above whatever is below: up on a roof or a hill the wind gets stronger.
		var at = camera.WorldPosition;
		var tr = Scene.Trace.Ray( at, at + Vector3.Down * 4000 ).WithoutTags( "player", "trigger", "debris" ).Run();
		var above = tr.Hit ? tr.Distance : 4000;
		height = height.LerpTo( above, Time.Delta * 0.5f );
		var strength = 0.10f + 0.25f * Math.Clamp( (height - 150) / 2500, 0, 1 );

		wind.Position = at;
		wind.DistanceAttenuation = false;
		wind.OcclusionEnabled = false;
		wind.Volume = MathX.Lerp( wind.Volume, strength * master, Time.Delta * 1.5f );
	}

	protected override void OnDisabled()
	{
		if ( wind.IsValid() ) wind.Stop( 1 );
	}
}
