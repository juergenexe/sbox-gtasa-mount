namespace GtaSa;

/// <summary>
/// Getting in and out of cars the game's way: the get-in clip from the driver's door into the seat, the get-out
/// clip back to the door (held there while it plays), and pulling a driver out before getting in.
/// </summary>
public sealed partial class GtaPlayerBody
{
	string carMove = "none";
	TimeUntil carMoveEnds;
	Transform? carDoor; // the door the clip is played from (body origin, in the world)
	BaseChair lastSeat;
	Vector3 heldAt;
	BaseChair carChair; // getting into this one: the door moves with the car

	/// <summary>Cars only: bikes, boats and aircraft have their own ways on and off.</summary>
	static bool IsCar( BaseChair chair ) => chair.IsValid() && chair.GameObject.Root.GetComponent<GtaCraft>() is null
		&& chair.GameObject.Root.GetComponent<GtaTrain>() is null && chair.SeatPosition.IsValid()
		&& chair.GameObject.Root.WorldTransform.PointToLocal( chair.SeatPosition.WorldPosition ).y > -5;

	/// <summary>A bike with the game's getting on and off clips for its riding style, or null.</summary>
	static string BikeStyle( BaseChair chair ) => chair.IsValid() && chair.SeatPosition.IsValid()
		&& chair.GameObject.Root.GetComponent<GtaCraft>() is { Kind: GtaCraft.Kinds.Bike or GtaCraft.Kinds.Bmx, RideStyle: { } style }
		&& PedGraphLoader.BikeAnims.ContainsKey( style ) ? style : null;

	/// <summary>Where the body stands beside a bike to get on (or ends up getting off): body origin, facing along it.</summary>
	static Transform BikeSide( BaseChair chair, Vector3 door )
	{
		var seat = chair.SeatPosition;
		var sitting = seat.WorldPosition + seat.WorldRotation * (Vector3.Up * 6 + RideOffset( chair ));
		var level = Rotation.FromYaw( seat.WorldRotation.Yaw() );
		return new Transform( sitting + level * door, level );
	}

	/// <summary>The bike style of the clip playing (kept while getting off, when the seat is gone).</summary>
	string bikeStyle;
	BaseChair bikeChair;

	/// <summary>The driver's door of a seat: where the body stands for the clips (body origin, facing along the car).</summary>
	public static Transform DoorOf( BaseChair chair )
	{
		var seat = chair.SeatPosition;
		var sitting = seat.WorldPosition + seat.WorldRotation.Up * 6;
		return new Transform( sitting + seat.WorldRotation * PedGraphLoader.DoorFromSeat, Rotation.FromYaw( seat.WorldRotation.Yaw() ) );
	}

	/// <summary>Stand at a car's door and pull its driver out (the game's carjack); the seat follows when it's done.</summary>
	public void PullOut( BaseChair chair )
	{
		if ( !IsCar( chair ) ) return;
		Play( "pullout", PedGraphLoader.PullOutSeconds, DoorOf( chair ), chair );
		Hold();
	}

	void Play( string move, float seconds, Transform door, BaseChair chair = null )
	{
		if ( move is "getin" or "getout" or "pullout" && chair.IsValid() ) GtaCarDoor.Swing( chair.GameObject.Root, seconds + 0.3f );
		carMove = move;
		carMoveEnds = seconds;
		carDoor = door;
	}

	/// <summary>Keep the player still at the door while a clip plays there.</summary>
	void Hold()
	{
		if ( carDoor is not { } door || !Controller.IsValid() || Controller.IsProxy ) return;
		heldAt = door.Position - Vector3.Up * footLift;
		Controller.WorldPosition = heldAt;
		if ( Controller.Body is { } rb ) rb.Velocity = 0;
	}

	void UpdateCarMove( BaseChair seated )
	{
		// Sat down: the get-in clip, from the door.
		if ( seated.IsValid() && seated != lastSeat && IsCar( seated ) )
		{
			Play( "getin", PedGraphLoader.GetInSeconds, DoorOf( seated ), seated );
			carChair = seated;
		}

		// Got on a bike: the jump-on clip from its left side.
		if ( seated.IsValid() && seated != lastSeat && BikeStyle( seated ) is { } style )
		{
			bikeStyle = style;
			bikeChair = seated;
			var clips = PedGraphLoader.BikeAnims[style];
			Play( "geton", clips.GetOnSeconds, BikeSide( seated, clips.OnDoor ) );
		}

		// Got off one: the get-off clip, from the seat down to beside it, held there until it's done.
		if ( !seated.IsValid() && lastSeat.IsValid() && BikeStyle( lastSeat ) is { } offStyle && Controller.IsValid() )
		{
			bikeStyle = offStyle;
			var clips = PedGraphLoader.BikeAnims[offStyle];
			Play( "getoff", clips.GetOffSeconds, BikeSide( lastSeat, clips.OffDoor ) );
			Hold();
		}

		// Got out: back to the door and the get-out clip, held there until it's done.
		if ( !seated.IsValid() && lastSeat.IsValid() && IsCar( lastSeat ) && Controller.IsValid() )
		{
			Play( "getout", PedGraphLoader.GetOutSeconds, DoorOf( lastSeat ), lastSeat );
			Hold();
		}
		lastSeat = seated;

		if ( carMove != "none" && carMoveEnds )
		{
			carMove = "none";
			carDoor = null;
		}

		// Standing at the door (getting out, pulling someone out): stay put.
		if ( carMove is "getout" or "pullout" or "getoff" && Controller.IsValid() && !Controller.IsProxy )
		{
			Controller.WorldPosition = heldAt;
			if ( Controller.Body is { } rb ) rb.Velocity = 0;
		}
	}

	/// <summary>Where the body goes while a car clip plays, or null.</summary>
	Transform? CarMovePlacement() => carMove switch
	{
		"none" => null,
		"getin" when carChair.IsValid() => DoorOf( carChair ),
		"geton" when bikeChair.IsValid() && bikeStyle is not null => BikeSide( bikeChair, PedGraphLoader.BikeAnims[bikeStyle].OnDoor ),
		_ => carDoor,
	};

	/// <summary>The riding style to show: the bike's while getting on or off it.</summary>
	string MovingBikeStyle => carMove is "geton" or "getoff" ? bikeStyle : null;
}

/// <summary>
/// The driver's door swinging open while someone gets in, gets out or is pulled out, then shut again. The door is
/// a panel bone on the car's rigged model, placed at the game's door frame, which is on the hinge.
/// </summary>
public sealed class GtaCarDoor : Component
{
	const string Bone = GtaCarDamage.PanelPrefix + "door_lf";
	const float OpenAngle = 62;

	SkinnedModelRenderer renderer;
	TimeUntil closes;
	float angle;

	/// <summary>Open the driver's door of this car for a while.</summary>
	public static void Swing( GameObject car, float seconds )
	{
		if ( !car.IsValid() || car.GetComponent<SkinnedModelRenderer>() is null ) return;
		var door = car.GetOrAddComponent<GtaCarDoor>();
		door.closes = seconds;
	}

	protected override void OnStart() => renderer = GetComponent<SkinnedModelRenderer>();

	protected override void OnUpdate()
	{
		var target = closes ? 0 : OpenAngle;
		angle = MathX.Approach( angle, target, Time.Delta * (target > angle ? 240 : 160) );
		if ( !renderer.IsValid() || renderer.SceneModel is not { } model || renderer.Model is not { } m ) return;
		// The animation system owns bone objects, so the door is turned with an override on the drawn model.
		foreach ( var name in new[] { Bone, Bone + GtaCarDamage.DamagedSuffix } )
		{
			if ( !m.Bones.HasBone( name ) ) continue;
			var bone = m.Bones.GetBone( name );
			var rest = bone.LocalTransform;
			if ( renderer.GetBoneObject( bone ) is { } boneObject ) boneObject.Flags &= ~GameObjectFlags.ProceduralBone;
			model.SetBoneOverride( bone.Index, rest.WithRotation( rest.Rotation * Rotation.FromYaw( -angle ) ) ); // the back edge swings out to the left
		}
	}
}
