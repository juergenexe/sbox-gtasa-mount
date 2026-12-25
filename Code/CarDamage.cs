namespace GtaSa;

/// <summary>
/// Car damage like San Andreas: crashes, bullets and blasts wear the car down, and the panel nearest each hit
/// (bonnet, boot, doors, bumpers, windscreen) swaps to the game's own damaged version of it. Badly hurt, the engine
/// smokes; nearly done, it catches fire, burns for a few seconds and blows up, leaving a burnt-out wreck.
/// </summary>
public sealed class GtaCarDamage : Component, Component.IDamageable, Component.ICollisionListener
{
	internal const string PanelPrefix = "panel_";
	internal const string DamagedSuffix = "_dam";

	public const float MaxHealth = 1000;
	const float SmokeBelow = 650, FireBelow = 250, BurnPerSecond = 22; // as the game: white smoke, black, fire, then about ten seconds

	[Sync( SyncFlags.FromHost )] public float Health { get; private set; } = MaxHealth;
	[Sync( SyncFlags.FromHost )] public long DamagedPanels { get; private set; }
	[Sync( SyncFlags.FromHost )] public bool Wrecked { get; private set; }

	/// <summary>Panels knocked clean off (doors, bonnet, boot, bumpers), by index.</summary>
	[Sync( SyncFlags.FromHost )] public long LostPanels { get; private set; }

	long shownLost = -1;

	/// <summary>Tyres shot out, one bit per corner (fl, fr, rl, rr).</summary>
	[Sync( SyncFlags.FromHost )] public int BurstTyres { get; private set; }
	int shownTyres = -1;

	/// <summary>The parts the game lets fall off; wings and the windscreen stay on, dented or cracked.</summary>
	static bool Detachable( string panel ) =>
		panel.Contains( "door" ) || panel.Contains( "bonnet" ) || panel.Contains( "boot" ) || panel.Contains( "bump" );

	SkinnedModelRenderer renderer;
	readonly List<string> panels = new();
	long shownPanels = -1;
	bool shownWreck;
	GameObject smoke, fire;
	TimeSince sinceHit;
	TimeSince sinceStart;

	protected override void OnStart()
	{
		sinceStart = 0;
		// Cars only: bikes, boats and aircraft keep themselves upright in GtaCraft.
		if ( GetComponent<GtaCraft>() is null && GetComponent<GtaCarStability>() is null ) AddComponent<GtaCarStability>();
		renderer = GetComponent<SkinnedModelRenderer>();
		if ( renderer?.Model is { } model )
		{
			for ( var i = 0; i < model.Bones.AllBones.Count; i++ )
			{
				var name = model.Bones.AllBones[i].Name;
				if ( name.StartsWith( PanelPrefix ) && !name.EndsWith( DamagedSuffix ) ) panels.Add( name );
			}
		}
	}

	// ------------------------------------------------------------------ taking damage (host)

	void IDamageable.OnDamage( in DamageInfo damage )
	{
		if ( IsProxy || Wrecked ) return;

		// A shot through the window at whoever's driving hits them, not the car (the car's shell is in the way of
		// the ped's own hitboxes).
		if ( !damage.Tags.Has( "explosion" ) && GetComponentInChildren<BaseChair>() is { } seat
			&& seat.GetOccupant<Sandbox.Npcs.BaseNpc>() is { } npc && npc.IsValid()
			&& npc.GetComponentInChildren<SkinnedModelRenderer>() is { } pedBody
			&& pedBody.Bounds.Grow( 6 ).Contains( damage.Position ) && damage.Position.z > pedBody.Bounds.Center.z - 6 )
		{
			(npc as IDamageable).OnDamage( damage );
			return;
		}

		// Bullets chip away (the sandbox's guns hit about half as hard as the game's, so they count double: a
		// pistol sets a car alight in thirty-odd shots, as it does there); a rocket or grenade wrecks it outright.
		var blast = damage.Tags.Has( "explosion" ) || damage.Tags.Has( "blast" );
		var amount = damage.Damage * (blast ? 10 : 1.4f);

		// A shot that hits a tyre bursts it, like the game's.
		if ( !blast && TyreAt( damage.Position ) is { } tyre && (BurstTyres & (1 << tyre)) == 0 )
		{
			BurstTyres |= 1 << tyre;
			TyrePop( damage.Position );
			Hurt( amount * 0.25f, damage.Position, panelChance: 0 );
			return;
		}

		// The windscreen cracks at the first shot; other panels dent now and then.
		var chance = damage.Damage > 40 ? 1 : Nearest( damage.Position, maxDistance: 60 ) is { } hit && panels[hit].Contains( "windscreen" ) ? 1 : 0.35f;
		Hurt( amount, damage.Position, panelChance: chance );
	}

	/// <summary>The corner whose tyre is at a point, if any.</summary>
	int? TyreAt( Vector3 point )
	{
		if ( !renderer.IsValid() ) return null;
		for ( var i = 0; i < RiggedVehicleLoader.Corners.Length; i++ )
		{
			if ( renderer.GetBoneObject( $"wheel_{RiggedVehicleLoader.Corners[i].Corner}" ) is not { } bone ) continue;
			if ( bone.WorldPosition.Distance( point ) < 26 ) return i;
		}
		return null;
	}

	[Rpc.Broadcast]
	void TyrePop( Vector3 at )
	{
		// A low, pitched-down gunshot from the weapons bank stands in for the bang.
		var file = SoundFile.Load( VehicleSoundBanks.Path( 136, 1 ) );
		if ( file is null ) return;
		var handle = Sound.PlayFile( file );
		if ( !handle.IsValid() ) return;
		handle.Position = at;
		handle.Pitch = 0.6f;
	}

	/// <summary>A flat tyre drags that corner: the car pulls towards it and won't go as fast.</summary>
	void DragFlatTyres()
	{
		if ( BurstTyres == 0 || GetComponent<Rigidbody>() is not { } body || !renderer.IsValid() ) return;
		for ( var i = 0; i < 4; i++ )
		{
			if ( (BurstTyres & (1 << i)) == 0 ) continue;
			if ( renderer.GetBoneObject( $"wheel_{RiggedVehicleLoader.Corners[i].Corner}" ) is not { } bone ) continue;
			var at = bone.WorldPosition;
			var velocity = body.GetVelocityAtPoint( at ).WithZ( 0 );
			if ( velocity.Length < 20 ) continue;
			// About 2 m/s² of drag per flat, at that corner.
			body.ApplyForceAt( at, -velocity.Normal * body.Mass * 2f * GtaConvert.Scale );
		}
	}

	void ICollisionListener.OnCollisionStart( Collision collision )
	{
		if ( IsProxy || Wrecked ) return;

		// Just made (it settles onto the road), or the road under the wheels and the kerbs it rolls over: not crashes.
		if ( sinceStart < 3 ) return;
		var normal = collision.Contact.Normal;
		if ( MathF.Abs( normal.z ) > 0.7f ) return;

		// Speed into the surface, in metres a second; knocks and scrapes do nothing.
		var speed = MathF.Abs( collision.Contact.NormalSpeed ) / GtaConvert.Scale;
		// GTA cars shrug off a lot: a 70 km/h wall costs a few percent, a flat-out head-on about half.
		if ( speed < 9 ) return;

		Hurt( (speed - 9) * (speed - 9) * 0.5f, collision.Contact.Point, panelChance: speed > 12 ? 1 : 0.35f );
	}

	void Hurt( float amount, Vector3 at, float panelChance )
	{
		if ( amount <= 0 ) return;
		Health = MathF.Max( 0, Health - amount );
		sinceHit = 0;

		if ( Random.Shared.Float() > panelChance ) return;

		// A hit on a panel that's already smashed can knock it off; otherwise the nearest whole one gets smashed.
		if ( Nearest( at, damaged: true ) is { } loose && Detachable( panels[loose] ) && Random.Shared.Float() < 0.5f )
			LostPanels |= 1L << loose;
		else if ( Nearest( at ) is { } panel )
			DamagedPanels |= 1L << panel;
	}

	/// <summary>The intact (or, with <paramref name="damaged"/>, the smashed) panel closest to a point on the car, by index.</summary>
	int? Nearest( Vector3 point, bool damaged = false, float maxDistance = 120 )
	{
		int? best = null;
		var bestDistance = float.MaxValue;
		for ( var i = 0; i < panels.Count && i < 63; i++ )
		{
			if ( ((DamagedPanels & (1L << i)) != 0) != damaged || (LostPanels & (1L << i)) != 0 ) continue;
			if ( renderer.GetBoneObject( panels[i] ) is not { } bone ) continue;
			var d = bone.WorldPosition.Distance( point );
			if ( d < bestDistance ) { bestDistance = d; best = i; }
		}
		return bestDistance < maxDistance ? best : null;
	}

	protected override void OnFixedUpdate()
	{
		if ( IsProxy || Wrecked ) return;
		DragFlatTyres();

		// On fire: it burns down on its own, then goes up.
		if ( Health < FireBelow ) Health = MathF.Max( 0, Health - BurnPerSecond * Time.Delta );
		if ( Health <= 0 ) Explode();
	}

	void Explode()
	{
		Wrecked = true;
		DamagedPanels = (1L << Math.Min( panels.Count, 63 )) - 1;
		BurstTyres = 0b1111; // burnt out, down on its rims

		// The blast takes some of it apart.
		for ( var i = 0; i < panels.Count && i < 63; i++ )
			if ( Detachable( panels[i] ) && Random.Shared.Float() < 0.5f ) LostPanels |= 1L << i;

		var centre = renderer?.Bounds.Center ?? WorldPosition;
		var blast = GameObject.Clone( "/prefabs/engine/explosion_med.prefab", new Transform( centre ) );
		if ( blast.IsValid() && Networking.IsActive ) blast.NetworkSpawn();

		if ( GetComponent<Rigidbody>() is { } body )
			body.ApplyImpulse( Vector3.Up * body.Mass * 350 + Vector3.Random.WithZ( 0 ) * body.Mass * 80 );

		EjectDriver();

		// Nobody drives a burnt-out shell: the AI gives up, the engine dies, and the seat is out of use.
		if ( GetComponent<GtaDriver>() is { } driver ) driver.Destroy();
		if ( GetComponent<GtaVehicleAudio>() is { } audio ) audio.AiDriving = false;
		if ( GetComponentInChildren<BaseChair>() is { } chair ) chair.Enabled = false;
	}

	static async Task RemoveLater( GameObject go, float seconds )
	{
		await GameTask.DelaySeconds( seconds );
		if ( go.IsValid() ) go.Destroy();
	}

	/// <summary>
	/// A player sitting in something that blows up doesn't survive it either: thrown out and killed by the blast.
	/// </summary>
	internal static void KillRider( BaseChair chair, GameObject cause )
	{
		if ( chair?.GetOccupant() is not { } rider || !rider.IsValid() ) return;
		chair.Eject( rider );
		var kill = new DamageInfo( 5000, cause, cause ) { Position = rider.WorldPosition };
		kill.Tags.Add( "explosion" );
		foreach ( var damageable in rider.GameObject.Components.GetAll<IDamageable>() )
			damageable.OnDamage( kill );
	}

	/// <summary>The traffic driver doesn't survive it: thrown out of the car as a ragdoll.</summary>
	void EjectDriver()
	{
		KillRider( GetComponentInChildren<BaseChair>(), GameObject );

		// A real ped at the wheel: out of the seat, blown clear, and killed (the engine makes the ragdoll).
		var chair = GetComponentInChildren<BaseChair>();
		if ( chair?.GetOccupant<Sandbox.Npcs.BaseNpc>() is { } npc && npc.IsValid() )
		{
			npc.ExitSeat( WorldPosition + WorldRotation.Left * 120 + Vector3.Up * 40 );
			npc.Launch( Vector3.Up * 400 + WorldRotation.Left * Random.Shared.Float( -250, 250 ) );
			var kill = new DamageInfo( 5000, GameObject, GameObject ) { Position = WorldPosition };
			kill.Tags.Add( "explosion" );
			(npc as IDamageable).OnDamage( kill );
			return;
		}

		RagdollDriver( GameObject, Vector3.Up * 500 + WorldRotation.Left * Random.Shared.Float( -300, 300 ) );
	}

	/// <summary>
	/// The traffic driver sitting at the wheel of <paramref name="car"/> goes limp: out of the seat as a ragdoll,
	/// moving off at <paramref name="velocity"/>. The car is left to roll to a stop. False if there was nobody.
	/// </summary>
	internal static bool RagdollDriver( GameObject car, Vector3 velocity )
	{
		var seat = car.GetComponentInChildren<BaseChair>()?.SeatPosition;
		var driver = seat?.Children.FirstOrDefault( c => c.Name == "driver" );
		if ( !driver.IsValid() || driver.GetComponent<SkinnedModelRenderer>() is not { } body ) return false;

		driver.GetComponent<GtaSittingPose>()?.Destroy();
		foreach ( var c in driver.Components.GetAll<Collider>().ToList() ) c.Destroy();
		driver.GetComponent<GtaSeatedDriver>()?.Destroy();
		driver.SetParent( null, true );
		body.UseAnimGraph = false;

		var physics = driver.AddComponent<ModelPhysics>();
		physics.Model = body.Model;
		physics.Renderer = body;
		if ( physics.PhysicsGroup is { } group ) group.Velocity = velocity;

		driver.Tags.Add( "debris" );
		_ = RemoveLater( driver, 30 );
		if ( Networking.IsActive ) driver.NetworkSpawn();

		if ( car.GetComponent<GtaDriver>() is { } ai ) ai.Destroy();
		if ( car.GetComponent<GtaVehicleAudio>() is { } audio ) audio.AiDriving = false;
		return true;
	}

	// ------------------------------------------------------------------ how it looks (everyone)

	protected override void OnUpdate()
	{
		if ( !renderer.IsValid() ) return;

		if ( DamagedPanels != shownPanels || LostPanels != shownLost )
		{
			for ( var i = 0; i < panels.Count; i++ )
			{
				var damaged = i < 63 && (DamagedPanels & (1L << i)) != 0;
				var lost = i < 63 && (LostPanels & (1L << i)) != 0;
				var newlyLost = lost && (shownLost & (1L << i)) == 0;
				if ( newlyLost && shownLost != -1 ) DropPanel( panels[i] );
				renderer.SetBodyGroup( panels[i], lost ? 2 : damaged ? 1 : 0 );
			}
			shownPanels = DamagedPanels;
			shownLost = LostPanels;
		}

		if ( BurstTyres != shownTyres )
		{
			for ( var i = 0; i < 4; i++ )
				renderer.SetBodyGroup( RiggedVehicleLoader.TyreGroup( i ), (BurstTyres & (1 << i)) != 0 ? 1 : 0 );
			shownTyres = BurstTyres;
		}

		if ( Wrecked && !shownWreck )
		{
			shownWreck = true;
			Char( renderer );
		}

		var engine = EnginePosition();
		smoke = Effect( smoke, Health < SmokeBelow && !Wrecked || Wrecked && sinceHit < 20, "particles/smoke.prefab", engine, Health < FireBelow ? 0.9f : 0.5f );
		fire = Effect( fire, Health < FireBelow && !Wrecked || Wrecked && sinceHit < 12, "particles/fire.prefab", engine, 0.6f );
	}

	/// <summary>The shader tints per material, so a wreck gets charred copies of its own materials.</summary>
	static void Char( SkinnedModelRenderer renderer )
	{
		var materials = renderer.Materials;
		for ( var i = 0; i < materials.Count; i++ )
		{
			if ( materials.GetOriginal( i ) is not { } material ) continue;
			var burnt = material.CreateCopy();
			burnt.Set( "g_vGtaTint", new Vector4( 0.055f, 0.05f, 0.045f, 1 ) );
			burnt.Set( "g_flGtaRoughness", 1f );
			materials.SetOverride( i, burnt );
		}
	}

	/// <summary>
	/// A panel falling off as its own piece: a copy of the car showing only that part (the game's damaged version),
	/// with a rough box for physics, thrown with the car's speed and a knock outward. Local to each client.
	/// </summary>
	void DropPanel( string panel )
	{
		if ( renderer.GetBoneObject( panel ) is not { } source || renderer.Model is not { } model ) return;
		var place = source.WorldTransform.WithScale( 1 );

		var go = new GameObject( true, "car part" ) { WorldTransform = WorldTransform.WithScale( 1 ), NetworkMode = NetworkMode.Never };
		go.Tags.Add( "debris" );
		var part = go.AddComponent<SkinnedModelRenderer>();
		part.CopyFrom( renderer );
		part.UseAnimGraph = false;
		part.CreateBoneObjects = false;

		// Just this panel, smashed: no body, no wheels, no other panels.
		part.SetBodyGroup( RiggedVehicleLoader.BodyGroup, 1 );
		for ( var i = 0; i < 4; i++ ) part.SetBodyGroup( RiggedVehicleLoader.TyreGroup( i ), 2 );
		foreach ( var other in panels ) part.SetBodyGroup( other, other == panel ? 1 : 2 );
		if ( Wrecked ) Char( part );
		// The car's own paint job: the copy only has the model, whose paint placeholders show red.
		else if ( GetComponent<GtaCarPaint>() is { } paint )
		{
			var partPaint = go.AddComponent<GtaCarPaint>();
			partPaint.Model = paint.Model;
			partPaint.Primary = paint.Primary;
			partPaint.Secondary = paint.Secondary;
		}

		// A box roughly the shape of the part, from its hinge: doors hang back from theirs, the bonnet forward.
		var local = WorldTransform.PointToLocal( place.Position );
		var (offset, size) = panel.Contains( "door" ) ? (new Vector3( -20, 0, -8 ), new Vector3( 42, 5, 34 ))
			: panel.Contains( "bonnet" ) ? (new Vector3( 22, 0, 0 ), new Vector3( 44, 52, 5 ))
			: panel.Contains( "boot" ) ? (new Vector3( -16, 0, 0 ), new Vector3( 34, 52, 5 ))
			: (Vector3.Zero, new Vector3( 10, 64, 14 ));
		var box = go.AddComponent<BoxCollider>();
		box.Center = local + offset;
		box.Scale = size;

		var body = go.AddComponent<Rigidbody>();
		var out_ = (place.Position - WorldPosition).WithZ( 0 ).Normal;
		body.Velocity = (GetComponent<Rigidbody>()?.Velocity ?? Vector3.Zero) + out_ * Random.Shared.Float( 80, 200 ) + Vector3.Up * Random.Shared.Float( 60, 220 );
		body.AngularVelocity = Vector3.Random * 4;

		_ = RemoveLater( go, 45 );
	}

	/// <summary>Where the engine is: under the bonnet if the car has one, else the front of the car.</summary>
	Vector3 EnginePosition()
	{
		// The bonnet's bone sits at its hinge by the windscreen; the engine is further forward, at the bonnet's height.
		var b = renderer.Model?.Bounds ?? new BBox( -50, 50 );
		var height = b.Maxs.z * 0.5f;
		var bonnet = panels.FirstOrDefault( p => p.Contains( "bonnet" ) );
		if ( bonnet is not null && renderer.GetBoneObject( bonnet ) is { } go ) height = WorldTransform.PointToLocal( go.WorldPosition ).z;
		return WorldTransform.PointToWorld( new Vector3( b.Maxs.x * 0.6f, 0, height ) );
	}

	/// <summary>A local (unnetworked) effect that follows the car while <paramref name="on"/>.</summary>
	GameObject Effect( GameObject current, bool on, string prefab, Vector3 at, float scale )
	{
		if ( !on )
		{
			if ( current.IsValid() ) current.Destroy();
			return null;
		}

		if ( !current.IsValid() )
		{
			current = GameObject.Clone( prefab, new Transform( at ) );
			if ( !current.IsValid() ) return null;
			current.NetworkMode = NetworkMode.Never;
			current.SetParent( GameObject, true );
			current.LocalScale = scale;
		}

		current.WorldPosition = at;
		return current;
	}

	protected override void OnDestroy()
	{
		if ( smoke.IsValid() ) smoke.Destroy();
		if ( fire.IsValid() ) fire.Destroy();
	}
}


/// <summary>
/// A traffic driver at the wheel can be shot through the windows: enough hits and they slump out of the seat
/// as a ragdoll, and the car rolls to a stop.
/// </summary>
public sealed class GtaSeatedDriver : Component, Component.IDamageable
{
	float health = 60;

	void IDamageable.OnDamage( in DamageInfo damage )
	{
		if ( IsProxy ) return;
		health -= damage.Damage;
		if ( health > 0 ) return;
		var car = GameObject.Root;
		var push = (WorldPosition - damage.Position).WithZ( 0 ).Normal * 150 + Vector3.Up * 60;
		GtaCarDamage.RagdollDriver( car, push );
	}
}
