namespace GtaSa;

/// <summary>
/// A car's lamps, as the game works them: with the engine running after dark the headlights glow and throw a
/// beam down the road and the tail lamps glow red; braking (day or night) lights the tail lamps up bright.
/// The lamps are the car's own head and tail lamp materials (see ModelGeometry), lit through the renderer;
/// the beam and the red glow behind are real lights placed at the model's headlights and taillights dummies.
/// </summary>
public sealed class GtaCarLights : Component
{
	/// <summary>Where the lamps are, from the model's dummies (one side; the other is mirrored).</summary>
	[Property] public Vector3 HeadLamp { get; set; }
	[Property] public Vector3 TailLamp { get; set; }

	const float HeadGlow = 6, TailGlow = 1.5f, BrakeGlow = 6;

	SkinnedModelRenderer renderer;
	GtaVehicleAudio audio;
	GtaCarDamage damage;
	Rigidbody body;
	GtaTimeCycle time;
	SpotLight beam;
	PointLight tail;
	float lastSpeed;
	TimeSince sinceBraking = 10;

	protected override void OnStart()
	{
		renderer = GetComponent<SkinnedModelRenderer>();
		audio = GetComponent<GtaVehicleAudio>();
		damage = GetComponent<GtaCarDamage>();
		body = GetComponent<Rigidbody>();

		var front = new GameObject( GameObject, false, "headlight beam" ) { LocalPosition = HeadLamp.WithY( 0 ), LocalRotation = Rotation.FromPitch( 8 ), Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked };
		beam = front.AddComponent<SpotLight>();
		beam.LightColor = new Color( 1f, 0.93f, 0.8f ) * 2.5f;
		beam.Radius = 1400;
		beam.ConeOuter = 38;
		beam.ConeInner = 18;
		beam.Shadows = false;

		var back = new GameObject( GameObject, false, "tail glow" ) { LocalPosition = TailLamp.WithY( 0 ) + Vector3.Backward * 12, Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked };
		tail = back.AddComponent<PointLight>();
		tail.LightColor = new Color( 1f, 0.05f, 0.02f );
		tail.Radius = 160;
		tail.Shadows = false;
	}

	protected override void OnUpdate()
	{
		if ( !renderer.IsValid() ) return;
		time ??= Scene.GetAllComponents<GtaTimeCycle>().FirstOrDefault();

		var running = audio.IsValid() && audio.EngineOn && !(damage?.Wrecked ?? false);
		var dark = (time?.Daylight ?? 1) < 0.5f;

		// Braking: slowing down harder than rolling would (about 4 m/s²) while still moving.
		var speed = body.IsValid() ? Vector3.Dot( body.Velocity, WorldRotation.Forward ) : 0;
		var slowing = MathF.Abs( lastSpeed ) - MathF.Abs( speed );
		if ( running && MathF.Abs( speed ) > 0.5f * GtaConvert.Scale && Time.Delta > 0 && slowing / Time.Delta > 4 * GtaConvert.Scale ) sinceBraking = 0;
		lastSpeed = speed;
		var braking = running && sinceBraking < 0.35f;

		var head = running && dark ? HeadGlow : 0;
		var tailGlow = braking ? BrakeGlow : running && dark ? TailGlow : 0;
		renderer.Attributes.Set( "GtaHeadLamps", head );
		renderer.Attributes.Set( "GtaTailLamps", tailGlow );

		beam.GameObject.Enabled = head > 0;
		tail.GameObject.Enabled = tailGlow > 0;
		if ( tail.GameObject.Enabled ) tail.LightColor = new Color( 1f, 0.05f, 0.02f ) * (braking ? 2.5f : 0.8f);
	}
}
