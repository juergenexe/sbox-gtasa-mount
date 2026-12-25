namespace GtaSa;

/// <summary>
/// Keeps a car on its wheels through hard corners, the way the game's cars stay planted: while it's on the
/// ground and leaning less than <see cref="GiveUpAngle"/>, the roll is damped and eased back level. Past that (a
/// real crash, a ramp, a side hit) it's left to physics and can go over.
/// </summary>
public sealed class GtaCarStability : Component
{
	/// <summary>Leaning further than this, the car is going over anyway: let it.</summary>
	const float GiveUpAngle = 55;

	Rigidbody body;
	float height;

	protected override void OnStart()
	{
		body = GetComponent<Rigidbody>();
		height = GetComponent<ModelRenderer>()?.Model?.Bounds.Size.z ?? 60;
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy || !body.IsValid() || !body.MotionEnabled ) return;
		var rotation = WorldRotation;
		var up = rotation.Up;
		if ( up.z < MathF.Cos( GiveUpAngle.DegreeToRadian() ) ) return;

		// On the ground: something solid just under the car.
		var tr = Scene.Trace.Ray( WorldPosition + up * 10, WorldPosition - up * (height * 0.5f + 40) )
			.IgnoreGameObjectHierarchy( GameObject ).WithoutTags( "player", "npc", "debris", "ragdoll", "trigger" ).Run();
		if ( !tr.Hit ) return;

		var forward = rotation.Forward;
		var roll = MathF.Asin( Math.Clamp( rotation.Right.z, -1, 1 ) ); // radians, positive leaning onto the left side
		var angular = body.AngularVelocity;
		var rolling = Vector3.Dot( angular, forward );

		// The roll rate we'd like: back towards level, briskly but without a snap.
		var wanted = roll * 3.5f;
		var settled = MathX.Lerp( rolling, wanted, 1 - MathF.Exp( -Time.Delta * 10 ) );
		body.AngularVelocity = angular + forward * (settled - rolling);
	}
}
