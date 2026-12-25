namespace GtaSa;

/// <summary>
/// What the game's businesses sell, and what buying it does: food and drink to heal, Ammu-Nation's guns and
/// armour, a new look at the clothes shops, a workout at the gym, and a bed (and a new place to start from) at a
/// safehouse. Which shop you're in comes from the door you walked in by.
/// </summary>
public static class GtaShops
{
	public enum Effect { Heal, Weapon, Armour, Skin, Workout, Sleep }

	public sealed record Item( string Title, string Detail, int Price, Effect Effect, float Amount = 0, string Value = null );

	public sealed record Shop( string Title, string Verb, Item[] Items );

	static Item Meal( string title, string detail, int price, float heal ) => new( title, detail, price, Effect.Heal, heal );

	static Item Gun( string model, int price )
	{
		var stats = GtaWeaponStats.All.FirstOrDefault( w => w.Model == model );
		var title = stats?.Title ?? model;
		var detail = stats is null ? "" : stats.Hold switch
		{
			"thrown" => $"{stats.Clip} to throw",
			"pistol" => "Handgun",
			"shotgun" => "Shotgun",
			"smg" => "Sub-machine gun",
			_ => "Rifle",
		};
		return new( title, detail, price, Effect.Weapon, Value: model );
	}

	static readonly Shop Burgers = new( "Burgers", "Order", [
		Meal( "Small meal", "Burger and fries", 2, 25 ),
		Meal( "Medium meal", "Double, fries and a drink", 5, 50 ),
		Meal( "Large meal", "The works", 10, 100 ),
		Meal( "Salad", "Something green", 10, 100 ),
	] );

	static readonly Shop Chicken = new( "Fried chicken", "Order", [
		Meal( "Small bucket", "A few pieces", 2, 25 ),
		Meal( "Medium bucket", "Pieces and sides", 5, 50 ),
		Meal( "Family bucket", "Enough for the whole crew", 10, 100 ),
		Meal( "Salad", "Something green", 10, 100 ),
	] );

	static readonly Shop Pizza = new( "Pizza", "Order", [
		Meal( "Slice", "One slice, to go", 2, 25 ),
		Meal( "Pizza", "A whole one", 5, 50 ),
		Meal( "Party pizza", "Extra large, extra cheese", 10, 100 ),
		Meal( "Salad", "Something green", 10, 100 ),
	] );

	static readonly Shop Diner = new( "Diner", "Order", [
		Meal( "Coffee and a donut", "Sit down for five", 2, 25 ),
		Meal( "Breakfast", "Eggs, bacon, toast", 6, 60 ),
		Meal( "Blue-plate special", "Whatever's on today", 10, 100 ),
	] );

	static readonly Shop Store = new( "Store", "Buy", [
		Meal( "Snack", "Chips and a soda", 2, 20 ),
		Meal( "Sandwich", "Wrapped, cold", 4, 40 ),
		new( "Flowers", "For someone special", 5, Effect.Weapon, Value: "flowera" ),
		new( "Spray can", "For the walls", 25, Effect.Weapon, Value: "spraycan" ),
	] );

	static readonly Shop Bar = new( "Bar", "Order", [
		Meal( "Beer", "Cold, on tap", 3, 10 ),
		Meal( "Whiskey", "Neat", 6, 15 ),
		Meal( "Bar snacks", "Peanuts and fries", 4, 30 ),
	] );

	static readonly Shop Guns = new( "Ammu-Nation", "Buy", [
		new( "Body armour", "Full vest", 200, Effect.Armour, 100 ),
		Gun( "colt45", 200 ),
		Gun( "silenced", 600 ),
		Gun( "desert_eagle", 1200 ),
		Gun( "chromegun", 600 ),
		Gun( "sawnoff", 800 ),
		Gun( "shotgspa", 1000 ),
		Gun( "micro_uzi", 500 ),
		Gun( "tec9", 500 ),
		Gun( "mp5lng", 2000 ),
		Gun( "ak47", 3500 ),
		Gun( "m4", 4500 ),
		Gun( "cuntgun", 1000 ),
		Gun( "sniper", 5000 ),
		Gun( "grenade", 300 ),
		Gun( "teargas", 200 ),
		Gun( "satchel", 2000 ),
	] );

	static readonly Shop Clothes = new( "Clothes", "Wear", [
		new( "CJ", "Back to the usual", 0, Effect.Skin, Value: GtaSaMount.PlayerModel ),
		new( "Grove colours", "Green from head to toe", 50, Effect.Skin, Value: "fam1" ),
		new( "Grove casual", "Green, laid back", 50, Effect.Skin, Value: "fam2" ),
		new( "Street", "Hoodie and jeans", 80, Effect.Skin, Value: "bmyst" ),
		new( "Beach", "Shorts and a vest", 80, Effect.Skin, Value: "wmybe" ),
		new( "Work clothes", "Overalls", 100, Effect.Skin, Value: "wmymech" ),
		new( "Business", "A sharp suit", 400, Effect.Skin, Value: "wmybu" ),
		new( "DJ", "Headphones included", 250, Effect.Skin, Value: "bmydj" ),
		new( "Country", "Boots and a check shirt", 120, Effect.Skin, Value: "cwmyfr" ),
	] );

	static readonly Shop Gym = new( "Gym", "Train", [
		new( "Weights", "An hour on the bench: +10 max health", 0, Effect.Workout, 10 ),
		new( "Treadmill", "An hour running: +5 max health", 0, Effect.Workout, 5 ),
	] );

	static readonly Shop Safehouse = new( "Safehouse", "Choose", [
		new( "Sleep", "Six hours: wake up healed, and start here from now on", 0, Effect.Sleep, 6 ),
		new( "Nap", "An hour's rest", 0, Effect.Sleep, 1 ),
	] );

	static readonly (string Prefix, Shop Shop)[] Places =
	[
		("AMMUN", Guns), ("FDBURG", Burgers), ("FDCHICK", Chicken), ("FDPIZA", Pizza), ("FDDONUT", Diner),
		("DINER", Diner), ("TSDINER", Diner), ("X7_11", Store), ("X711", Store), ("BAR", Bar), ("UFOBAR", Bar),
		("STRIP", Bar), ("LASTRIP", Bar), ("CS", Clothes), ("CLOTH", Clothes), ("LACS", Clothes), ("GYM", Gym),
		("CARLS", Safehouse), ("SV", Safehouse),
	];

	/// <summary>The shop the local player is standing in, or null.</summary>
	public static Shop Here => GtaInteriors.Place is { } place ? Places.FirstOrDefault( p => place.StartsWith( p.Prefix ) ).Shop : null;

	/// <summary>Max health gained at the gym (it carries over from life to life, as the game's muscle does).</summary>
	public static float Fitness { get; private set; }

	/// <summary>Why buying didn't happen, or null when it did.</summary>
	public static string Buy( Item item, PlayerController controller )
	{
		if ( !controller.IsValid() ) return "Nobody to buy for";
		if ( GtaHud.Money < item.Price ) return "Not enough cash";

		var player = controller.GameObject.Components.GetAll().FirstOrDefault( c => c.GetType().Name == "Player" );
		var type = player is null ? null : Game.TypeLibrary.GetType( player.GetType() );
		float Get( string name, float fallback ) => type?.GetProperty( name )?.GetValue( player ) is float f ? f : fallback;
		void Set( string name, float value ) => type?.GetProperty( name )?.SetValue( player, value );

		switch ( item.Effect )
		{
			case Effect.Heal:
				var max = Get( "MaxHealth", 100 );
				if ( Get( "Health", max ) >= max ) return "You're full";
				Set( "Health", MathF.Min( max, Get( "Health", 0 ) + item.Amount ) );
				break;

			case Effect.Armour:
				var maxArmour = Get( "MaxArmour", 100 );
				if ( Get( "Armour", 0 ) >= maxArmour ) return "Already wearing one";
				Set( "Armour", maxArmour );
				break;

			case Effect.Weapon:
				if ( !GtaPickups.Give( controller, GtaSaMount.ResourcePath( $"entities/weapons/gtasa_{item.Value}", ".prefab" ) ) ) return "Can't carry that";
				break;

			case Effect.Skin:
				if ( GtaPlayerBody.LocalSkin == item.Value && GtaPlayerBody.UsePed ) return "Already wearing it";
				ConsoleSystem.SetValue( "gtasa_cj", 1 );
				ConsoleSystem.SetValue( "gtasa_skin", item.Value );
				break;

			case Effect.Workout:
				if ( Fitness >= 50 ) return "As fit as you'll get";
				Fitness = MathF.Min( 50, Fitness + item.Amount );
				Set( "MaxHealth", 100 + Fitness );
				Set( "Health", 100 + Fitness );
				PassTime( 1 );
				break;

			case Effect.Sleep:
				PassTime( item.Amount );
				Set( "Health", Get( "MaxHealth", 100 ) );
				if ( item.Amount >= 6 && GtaInteriors.Doorstep is { } door )
				{
					foreach ( var spawn in Game.ActiveScene.GetAllComponents<SpawnPoint>() )
						spawn.WorldTransform = new Transform( door.Position + Vector3.Up * 8, Rotation.FromYaw( door.Yaw ) );
				}
				break;
		}

		GtaHud.Money -= item.Price;
		return null;
	}

	/// <summary>The game's menu sounds: a till ring when it's bought, a buzz when it isn't.</summary>
	public static void Chime( bool bought )
	{
		if ( SoundFile.Load( VehicleSoundBanks.Path( 52, bought ? 16 : 3 ) ) is not { } file ) return;
		var sound = Sound.PlayFile( file );
		if ( sound.IsValid() ) sound.Volume = 0.8f;
	}

	/// <summary>The gym's extra health stays through death and respawning.</summary>
	public static void KeepFit( PlayerController controller )
	{
		if ( Fitness <= 0 || !controller.IsValid() ) return;
		var player = controller.GameObject.Components.GetAll().FirstOrDefault( c => c.GetType().Name == "Player" );
		if ( player is null || Game.TypeLibrary.GetType( player.GetType() )?.GetProperty( "MaxHealth" ) is not { } max ) return;
		if ( max.GetValue( player ) is float m && m < 100 + Fitness ) max.SetValue( player, 100 + Fitness );
	}

	static void PassTime( float hours )
	{
		if ( GtaTimeCycle.Current is { } clock ) clock.Hour = (clock.Hour + hours) % 24;
	}
}
