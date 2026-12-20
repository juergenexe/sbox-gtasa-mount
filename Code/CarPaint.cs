namespace GtaSa;

/// <summary>
/// A car's paint job, like the game picks it: one of the colour pairs data/carcols.dat lists for the model, from
/// the game's own colour table. Picked once by the host and synced, so everyone sees the same colour.
/// </summary>
public sealed class GtaCarPaint : Component
{
	[Property] public string Model { get; set; }

	/// <summary>Indices into the game's colour table; -1 until picked.</summary>
	[Property, Sync( SyncFlags.FromHost )] public int Primary { get; set; } = -1;
	[Property, Sync( SyncFlags.FromHost )] public int Secondary { get; set; } = -1;

	(int, int) applied = (-1, -1);

	protected override void OnStart()
	{
		if ( IsProxy || Primary >= 0 ) return;

		var cols = (Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount)?.CarCols;
		if ( cols is not { } c || Model is null || !c.Cars.TryGetValue( Model, out var jobs ) || jobs.Count == 0 ) return;
		(Primary, Secondary) = Random.Shared.FromList( jobs );
	}

	protected override void OnUpdate()
	{
		if ( Primary < 0 || applied == (Primary, Secondary) ) return;
		if ( (Sandbox.Mounting.Directory.Get( GtaSaMount.MountIdent ) as GtaSaMount)?.CarCols is not { } cols ) return;
		if ( GetComponent<GtaCarDamage>() is { Wrecked: true } ) return;

		applied = (Primary, Secondary);
		var primary = Primary < cols.Palette.Count ? cols.Palette[Primary] : Color.Gray;
		var secondary = Secondary >= 0 && Secondary < cols.Palette.Count ? cols.Palette[Secondary] : Color.White;

		foreach ( var renderer in GetComponentsInChildren<ModelRenderer>() )
		{
			var materials = renderer.Materials;
			for ( var i = 0; i < materials.Count; i++ )
			{
				if ( materials.GetOriginal( i ) is not { } material || material.Name is not { } name ) continue;
				var colour = name.Contains( "_paint1_" ) ? primary : name.Contains( "_paint2_" ) ? secondary : (Color?)null;
				if ( colour is not { } paint ) continue;

				var copy = material.CreateCopy();
				copy.Set( "g_vGtaTint", new Vector4( paint.r, paint.g, paint.b, 1 ) );
				materials.SetOverride( i, copy );
			}
		}
	}
}
