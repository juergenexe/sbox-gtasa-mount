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
		Play( "pullout", PedGraphLoader.PullOutSeconds, DoorOf( chair ) );
		Hold();
	}

	void Play( string move, float seconds, Transform door )
	{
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
			Play( "getin", PedGraphLoader.GetInSeconds, DoorOf( seated ) );
			carChair = seated;
		}

		// Got out: back to the door and the get-out clip, held there until it's done.
		if ( !seated.IsValid() && lastSeat.IsValid() && IsCar( lastSeat ) && Controller.IsValid() )
		{
			Play( "getout", PedGraphLoader.GetOutSeconds, DoorOf( lastSeat ) );
			Hold();
		}
		lastSeat = seated;

		if ( carMove != "none" && carMoveEnds )
		{
			carMove = "none";
			carDoor = null;
		}

		// Standing at the door (getting out, pulling someone out): stay put.
		if ( carMove is "getout" or "pullout" && Controller.IsValid() && !Controller.IsProxy )
		{
			Controller.WorldPosition = heldAt;
			if ( Controller.Body is { } rb ) rb.Velocity = 0;
		}
	}

	/// <summary>Where the body goes while a car clip plays, or null.</summary>
	Transform? CarMovePlacement() => carMove == "none" ? null : carMove == "getin" && carChair.IsValid() ? DoorOf( carChair ) : carDoor;
}
