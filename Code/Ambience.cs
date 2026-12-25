namespace GtaSa;

/// <summary>
/// The background sound of the streets, from the game's own ambience loops: a city bed that never quite goes
/// silent, and birds and distant life by day. It follows the listener, quietens indoors and fades between day
/// and night.
///
/// Console: gtasa_ambience 0 turns it off.
/// </summary>
[Title( "GTA Ambience" ), Category( "GTA San Andreas" ), Icon( "graphic_eq" )]
public sealed class GtaAmbience : Component
{
	[ConVar( "gtasa_ambience", Saved = true, Help = "Play the game's background sounds of the streets (0 turns them off)." )]
	public static float Volume { get; set; } = 1;

	// GENRL banks holding long looping beds: 58 has two steady loops, 75 eight ten-second loops of outdoor life.
	const int BedBank = 58, LifeBank = 75;

	SoundHandle bed, life;
	TimeSince sinceLife = 100;
	float lifeLength = 10;

	protected override void OnUpdate()
	{
		if ( Scene.Camera is not { } camera ) return;
		var hour = GtaTimeCycle.Current?.Hour ?? 12;
		var day = hour is >= 6 and < 20;
		var indoors = GtaInteriors.Current != 0;
		var master = Math.Clamp( Volume, 0, 2 ) * (indoors ? 0.15f : 1);

		// The bed: one loop by day and the other by night.
		var bedPath = VehicleSoundBanks.Path( BedBank, day ? 0 : 1 );
		if ( !bed.IsValid() || bed.IsStopped || bedName != bedPath )
		{
			if ( bed.IsValid() ) bed.Stop( 2 );
			bed = Play( bedPath );
			bedName = bedPath;
		}
		Shape( bed, camera, 0.32f * master );

		// Life: a new ten-second take every so often by day, crossfaded.
		if ( day && sinceLife > lifeLength - 1.5f )
		{
			if ( life.IsValid() ) life.Stop( 1.5f );
			life = Play( VehicleSoundBanks.Path( LifeBank, Random.Shared.Int( 0, 7 ) ) );
			sinceLife = 0;
		}
		else if ( !day && life.IsValid() )
		{
			life.Stop( 3 );
			life = default;
		}
		Shape( life, camera, 0.22f * master );
	}

	string bedName;

	static SoundHandle Play( string path )
	{
		if ( SoundFile.Load( path ) is not { } file ) return default;
		var handle = Sound.PlayFile( file );
		if ( handle.IsValid() ) handle.Volume = 0;
		return handle;
	}

	/// <summary>All around the listener, never coming from a place.</summary>
	static void Shape( SoundHandle handle, CameraComponent camera, float volume )
	{
		if ( !handle.IsValid() ) return;
		handle.Position = camera.WorldPosition;
		handle.DistanceAttenuation = false;
		handle.OcclusionEnabled = false;
		handle.Volume = MathX.Lerp( handle.Volume, volume, Time.Delta * 2 );
	}

	protected override void OnDisabled()
	{
		if ( bed.IsValid() ) bed.Stop( 1 );
		if ( life.IsValid() ) life.Stop( 1 );
	}
}
