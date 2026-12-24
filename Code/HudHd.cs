namespace GtaSa;

/// <summary>
/// The HD HUD: the same things in the same places as the classic one (radar bottom left; clock, weapon, bars,
/// money and wanted level top right; area and vehicle names bottom right), redrawn in vector shapes and clean
/// fonts at screen resolution, with soft shadows and a little animation. gtasa_hud_style classic brings back
/// the game's own pixel fonts.
/// </summary>
public sealed partial class GtaHud
{
	// A cleaner palette in the same spirit as the game's.
	static readonly Color HdHealth = new Color32( 226, 52, 58 );
	static readonly Color HdArmour = new Color32( 236, 240, 246 );
	static readonly Color HdMoney = new Color32( 112, 214, 96 );
	static readonly Color HdStar = new Color32( 255, 196, 58 );
	static readonly Color HdZone = new Color32( 236, 242, 255 );
	static readonly Color HdVehicle = new Color32( 140, 226, 120 );
	static readonly Color HdWaypoint = new Color32( 255, 80, 170 );
	static readonly Color Glass = new Color( 0.04f, 0.05f, 0.07f, 0.55f );

	float _healthTrail = 1, _armourTrail = 1;

	/// <summary>One unit of HD layout: a thousandth of the screen's height.</summary>
	static float U( Vector2 screen ) => screen.y / 1000f;

	// ----- top right -------------------------------------------------------------------------------------------

	void DrawPlayerInfoHd( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, Vector2 screen )
	{
		var u = U( screen );
		var right = screen.x - 44 * u;
		var top = 34 * u;

		// Clock.
		var hour = GtaTimeCycle.Current?.Hour ?? 12;
		var clock = $"{(int)hour:00}:{(int)(hour % 1 * 60):00}";
		var clockSize = HudKit.Draw( hud, HudKit.Text( clock, 44 * u, Color.White, weight: 800, outline: 2.5f * u, shadow: 3 * u ), new Vector2( right, top ), TextFlag.RightTop );

		// Armour and health, under the clock.
		var barW = 200 * u;
		var barH = 15 * u;
		var y = top + clockSize.y + 8 * u;
		var health = Get<float>( _player, _playerType, "Health" );
		var maxHealth = MathF.Max( 1, Get<float>( _player, _playerType, "MaxHealth" ) );
		var armour = Get<float>( _player, _playerType, "Armour" );
		var maxArmour = MathF.Max( 1, Get<float>( _player, _playerType, "MaxArmour" ) );
		var hp = Math.Clamp( health / maxHealth, 0, 1 );
		var ap = Math.Clamp( armour / maxArmour, 0, 1 );

		// A pale trail shows what you just lost, draining after a moment.
		_healthTrail = hp > _healthTrail ? hp : MathX.Lerp( _healthTrail, hp, Time.Delta * 2.5f );
		_armourTrail = ap > _armourTrail ? ap : MathX.Lerp( _armourTrail, ap, Time.Delta * 2.5f );

		var barsTop = y;
		if ( armour > 0 )
		{
			BarHd( hud, new Rect( right - barW, y, barW, barH ), ap, _armourTrail, HdArmour, u );
			y += barH + 9 * u;
		}

		var low = hp <= 0.25f;
		var pulse = low ? 0.55f + 0.45f * MathF.Abs( MathF.Sin( Time.Now * 5 ) ) : 1;
		BarHd( hud, new Rect( right - barW, y, barW, barH ), hp, _healthTrail, HdHealth.WithAlpha( pulse ), u );
		y += barH + 12 * u;

		// Weapon badge to the left of the clock and bars, ammo in a pill underneath.
		var badge = 104 * u;
		var badgeCenter = new Vector2( right - barW - 22 * u - badge / 2, top + badge / 2 + 2 * u );
		HudKit.Image( hud, HudKit.Glow, badgeCenter + new Vector2( 0, 4 * u ), badge * 1.35f, Color.Black.WithAlpha( 0.55f ) );
		HudKit.Image( hud, HudKit.Disc, badgeCenter, badge, Glass );
		HudKit.Image( hud, HudKit.Ring, badgeCenter, badge, Color.White.WithAlpha( 0.28f ) );

		var weapon = Get<BaseCombatWeapon>( _inventory, _inventoryType, "ActiveWeapon" );
		var icon = WeaponIcon( a, weapon );
		if ( icon is not null ) HudKit.Image( hud, icon, badgeCenter, badge * 0.78f, Color.White );

		if ( weapon.IsValid() && weapon.UsesAmmo )
		{
			var unlimited = weapon.Ammo1 > 99999;
			var ammo = unlimited ? $"{weapon.Clip1}"
				: weapon.UsesClips ? $"{weapon.Clip1}  /  {weapon.Ammo1}"
				: $"{weapon.Ammo1 + weapon.Clip1}";
			var text = HudKit.Text( ammo, 17 * u, Color.White, HudKit.Body, 700 );
			var size = text.Measure();
			var pill = new Rect( badgeCenter.x - size.x / 2 - 10 * u, badgeCenter.y + badge / 2 - 8 * u, size.x + 20 * u, size.y + 4 * u );
			HudKit.Box( hud, pill, Color.Black.WithAlpha( 0.7f ), pill.Height / 2, 1 * u, Color.White.WithAlpha( 0.15f ) );
			HudKit.Draw( hud, text, pill.Center, TextFlag.Center );
		}

		// Money, counting up to the real amount.
		_shownMoney = Money > _shownMoney ? MathF.Min( Money, _shownMoney + MathF.Max( 1, (Money - _shownMoney) * 6 * Time.Delta ) ) : Money;
		var money = Money < 0 ? $"-${-(int)_shownMoney:N0}" : $"${(int)_shownMoney:N0}";
		y = MathF.Max( y, badgeCenter.y + badge / 2 + 18 * u );
		var moneySize = HudKit.Draw( hud, HudKit.Text( money, 40 * u, HdMoney, weight: 800, outline: 2.5f * u, shadow: 3 * u ), new Vector2( right, y ), TextFlag.RightTop );
		y += moneySize.y + 6 * u;

		// Wanted level: six stars, lit ones gold, the rest faint outlines.
		if ( WantedLevel > 0 )
		{
			var star = 34 * u;
			var gap = 4 * u;
			for ( var i = 0; i < 6; i++ )
			{
				var lit = 5 - i < WantedLevel && !(WantedFlashing && Time.Now % 0.5f < 0.25f);
				var c = new Vector2( right - star / 2 - i * (star + gap), y + star / 2 );
				if ( lit )
				{
					HudKit.Image( hud, HudKit.Glow, c, star * 1.8f, HdStar.WithAlpha( 0.35f ) );
					HudKit.Image( hud, HudKit.Star, c + new Vector2( 0, 2 * u ), star * 1.08f, Color.Black.WithAlpha( 0.6f ) );
					HudKit.Image( hud, HudKit.Star, c, star, HdStar );
				}
				else
				{
					HudKit.Image( hud, HudKit.Star, c, star, Color.Black.WithAlpha( 0.3f ) );
					HudKit.Image( hud, HudKit.StarOutline, c, star, Color.White.WithAlpha( 0.35f ) );
				}
			}
		}
	}

	static void BarHd( Sandbox.Rendering.HudPainter hud, Rect rect, float fraction, float trail, Color color, float u )
	{
		var r = rect.Height / 2;
		HudKit.Shadow( hud, rect, 3 * u, 0.5f );
		HudKit.Box( hud, rect, Color.Black.WithAlpha( 0.6f ), r, 1.5f * u, Color.Black.WithAlpha( 0.8f ) );

		var inner = rect.Shrink( 2.5f * u );
		var ir = inner.Height / 2;
		HudKit.Box( hud, inner, color.Darken( 0.7f ).WithAlpha( 0.6f * color.a ), ir );

		if ( trail > fraction + 0.002f )
		{
			var t = inner;
			t.Width = MathF.Max( inner.Height, inner.Width * trail );
			HudKit.Box( hud, t, Color.White.WithAlpha( 0.55f * color.a ), ir );
		}

		if ( fraction <= 0 ) return;
		var fill = inner;
		fill.Width = MathF.Max( inner.Height, inner.Width * fraction );
		HudKit.Box( hud, fill, color, ir );
		// A soft sheen along the top half.
		var sheen = fill;
		sheen.Height = fill.Height * 0.45f;
		sheen.Position += new Vector2( ir * 0.5f, fill.Height * 0.08f );
		sheen.Width = MathF.Max( 0, fill.Width - ir );
		HudKit.Box( hud, sheen, Color.White.WithAlpha( 0.22f * color.a ), sheen.Height / 2 );
	}

	// ----- bottom right ----------------------------------------------------------------------------------------

	void DrawNamesHd( Vector2 screen )
	{
		var hud = Scene.Camera.Hud;
		UpdateNames();
		var u = U( screen );
		var right = screen.x - 48 * u;
		var bottom = screen.y - 52 * u;

		if ( _vehicle is not null && _sinceVehicle < NameTime )
		{
			var alpha = Fade( _sinceVehicle );
			var slide = (1 - Math.Clamp( _sinceVehicle / 0.35f, 0, 1 )) * 30 * u;
			var size = HudKit.Draw( hud, HudKit.Text( _vehicle.ToUpperInvariant(), 28 * u, HdVehicle.WithAlpha( alpha ), HudKit.Body, 800, outline: 2 * u, shadow: 2 * u, spacing: 2 * u ), new Vector2( right + slide, bottom ), TextFlag.RightBottom );
			bottom -= size.y + 4 * u;
		}

		if ( _zone is not null && _sinceZone < NameTime )
		{
			var alpha = Fade( _sinceZone );
			var slide = (1 - Math.Clamp( _sinceZone / 0.35f, 0, 1 )) * 40 * u;
			HudKit.Draw( hud, HudKit.Text( _zone, 58 * u, HdZone.WithAlpha( alpha ), weight: 700, italic: true, outline: 3 * u, shadow: 4 * u ), new Vector2( right + slide, bottom ), TextFlag.RightBottom );
		}
	}

	// ----- middle ----------------------------------------------------------------------------------------------

	void DrawMessageHd( Sandbox.Rendering.HudPainter hud, Vector2 screen )
	{
		if ( _message is null || _sinceMessage > 4 ) return;
		var u = U( screen );
		var alpha = Math.Clamp( (4 - _sinceMessage) / 0.6f, 0, 1 ) * Math.Clamp( _sinceMessage / 0.3f, 0, 1 );
		// It lands from slightly larger, and spreads out a touch as it fades.
		var grow = 1 + (1 - Math.Clamp( _sinceMessage / 0.25f, 0, 1 )) * 0.25f;
		var spacing = (6 + _sinceMessage * 2) * u;
		var center = new Vector2( screen.x / 2, screen.y * 0.42f );
		HudKit.Image( hud, HudKit.Glow, center, 900 * u, Color.Black.WithAlpha( 0.35f * alpha ) );
		HudKit.Draw( hud, HudKit.Text( _message, 110 * u * grow, new Color( 0.86f, 0.12f, 0.14f, alpha ), weight: 900, italic: true, outline: 4 * u, shadow: 6 * u, spacing: spacing ), center, TextFlag.Center );
	}

	// ----- radar -----------------------------------------------------------------------------------------------

	void DrawRadarHd( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, CameraComponent camera, Vector2 screen )
	{
		var u = U( screen );
		var radius = 118 * u;
		var center = new Vector2( 52 * u + radius, screen.y - 52 * u - radius );

		var playerPos = _player.WorldPosition;
		var forward = camera.WorldRotation.Forward;
		var heading = MathF.Atan2( -forward.y, forward.x );
		var driving = Get<bool>( _player, _playerType, "IsDriving" );
		var speed = driving ? (_player.GameObject.Components.Get<Rigidbody>( FindMode.InAncestors )?.Velocity.Length ?? 0) : 0;
		var range = driving ? MathX.Lerp( 220, 350, MathX.Clamp( speed / GtaConvert.Scale / 40f, 0, 1 ) ) : 180f;

		if ( _radar is null || _sinceRadar > 1 / 30f )
		{
			_sinceRadar = 0;
			RenderRadar( a, playerPos, heading, range );
		}

		// Shadow, a dark rim, the map, then a fine ring on top.
		HudKit.Image( hud, HudKit.Glow, center + new Vector2( 0, 6 * u ), radius * 2.6f, Color.Black.WithAlpha( 0.6f ) );
		HudKit.Image( hud, HudKit.Disc, center, radius * 2 + 12 * u, new Color( 0.02f, 0.03f, 0.05f, 0.85f ) );
		if ( _radar is not null ) hud.DrawTexture( _radar, new Rect( center - radius, new Vector2( radius * 2 ) ) );
		HudKit.Image( hud, HudKit.Ring, center, radius * 2 + 6 * u, Color.White.WithAlpha( 0.35f ) );

		foreach ( var blip in Blips ) DrawBlipHd( hud, a, center, radius, playerPos, heading, range, blip.Position, blip.Icon, blip.Color, u );
		foreach ( var otherController in Scene.GetAllComponents<PlayerController>() )
		{
			var other = otherController.GameObject;
			if ( other == _player.GameObject ) continue;
			DrawBlipHd( hud, a, center, radius, playerPos, heading, range, other.WorldPosition, null, new Color32( 255, 140, 200 ), u );
		}
		if ( Waypoint is { } waypoint ) DrawBlipHd( hud, a, center, radius, playerPos, heading, range, waypoint, null, HdWaypoint, u, big: true );

		// The player's arrow, turned to where they face relative to the camera.
		var controller = _player.GetComponent<PlayerController>();
		var face = controller?.Renderer.IsValid() == true ? controller.Renderer.WorldRotation.Forward
			: controller.IsValid() ? controller.EyeAngles.WithPitch( 0 ).Forward : _player.WorldRotation.Forward;
		var playerHeading = MathF.Atan2( -face.y, face.x );
		var turn = (playerHeading - heading).RadianToDegree();
		var arrow = 30 * u;
		HudKit.Rotated( hud, HudKit.Arrow, center + new Vector2( 0, 2 * u ), arrow * 1.3f, turn, Color.Black.WithAlpha( 0.75f ) );
		HudKit.Rotated( hud, HudKit.Arrow, center, arrow, turn, Color.White );

		// North, a badge on the rim.
		var n = center + new Vector2( -MathF.Sin( heading ), -MathF.Cos( heading ) ) * (radius + 2 * u);
		var badge = 30 * u;
		HudKit.Image( hud, HudKit.Disc, n, badge, new Color( 0.06f, 0.07f, 0.1f, 0.95f ) );
		HudKit.Image( hud, HudKit.Ring, n, badge, Color.White.WithAlpha( 0.5f ) );
		HudKit.Draw( hud, HudKit.Text( "N", 18 * u, Color.White, weight: 800 ), n + new Vector2( 0, 0.5f * u ), TextFlag.Center );
	}

	void DrawBlipHd( Sandbox.Rendering.HudPainter hud, GtaHudAssets a, Vector2 center, float radius, Vector3 from, float heading, float range, Vector3 to, string icon, Color color, float u, bool big = false )
	{
		var d = to - from;
		var east = -d.y / GtaConvert.Scale;
		var north = d.x / GtaConvert.Scale;
		var x = (east * MathF.Cos( heading ) - north * MathF.Sin( heading )) / range;
		var y = -(east * MathF.Sin( heading ) + north * MathF.Cos( heading )) / range;
		var offset = new Vector2( x, y );
		// Places (shops and the like) only show nearby, as in the game; dots and the waypoint stay on the rim.
		if ( icon is not null && offset.Length > 0.94f ) return;
		var pinned = offset.Length > 0.94f;
		if ( pinned ) offset = offset.Normal * 0.94f;
		var p = center + offset * radius;

		var texture = icon is null ? null : a.Blip( icon );
		if ( texture is not null )
		{
			var size = 30 * u;
			HudKit.Image( hud, HudKit.Glow, p, size * 1.5f, Color.Black.WithAlpha( 0.5f ) );
			hud.DrawTexture( texture, new Rect( p - size / 2, new Vector2( size ) ) );
			return;
		}

		// A dot with a dark edge; a small arrow beside it says if it's well above or below you.
		var dot = (big ? 17 : 12) * u;
		HudKit.Image( hud, HudKit.Disc, p, dot + 5 * u, Color.Black.WithAlpha( 0.8f ) );
		HudKit.Image( hud, HudKit.Disc, p, dot, color );
		var dz = d.z / GtaConvert.Scale;
		if ( MathF.Abs( dz ) > 4 && !pinned )
			HudKit.Rotated( hud, HudKit.Arrow, p + new Vector2( dot * 0.9f, 0 ), dot * 0.8f, dz > 0 ? 0 : 180, Color.White );
	}
}
