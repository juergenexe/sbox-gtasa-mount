using System.Collections.Concurrent;
using GtaSa.Formats;

namespace GtaSa;

/// <summary>One sound from an SFX bank as an s&amp;box sound file.</summary>
internal sealed class SfxSoundLoader( SfxArchive.Sound sound ) : ResourceLoader<GtaSaMount>
{
	protected override object Load()
	{
		var pcm = Host.Sfx?.ReadPcm( sound );
		if ( pcm is null || pcm.Length < 4 ) return null;

		return SoundFile.FromPcm( Path, pcm, new SoundFile.PcmOptions
		{
			Channels = 1,
			Rate = (uint)sound.SampleRate,
			// Engines, horns and sirens loop from a point the bank gives; everything else has -1 there.
			LoopStart = sound.LoopOffset < sound.Length / 2 ? sound.LoopOffset : -1,
		} );
	}
}

/// <summary>
/// Picks a speech bank and a pain bank for each ped, matched to its gender by pitch.
/// The game's own ped-to-voice table lives in its executable, not in a data file, so this is a best fit:
/// every ped type always gets the same voice, and women get women's voices.
/// </summary>
internal sealed class VoiceCasting( GtaSaMount host )
{
	public const string SpeechPackage = "SPC_GA";
	public const string PainPackage = "PAIN_A";

	readonly ConcurrentDictionary<(int Package, int Bank), bool?> _female = new();
	readonly ConcurrentDictionary<string, (SfxArchive.Bank Speech, SfxArchive.Bank Pain)> _cast = new( StringComparer.OrdinalIgnoreCase );

	public (SfxArchive.Bank Speech, SfxArchive.Bank Pain) For( string model, bool female ) =>
		_cast.GetOrAdd( model, _ => (Pick( SpeechPackage, model, female ), PainBank( female ? 1 : 2 )) );

	/// <summary>
	/// PAIN_A holds three voices, in the game's order: Carl's own grunts and screams, then a woman's, then a man's.
	/// </summary>
	public SfxArchive.Bank PainBank( int number ) =>
		host.Sfx?.BanksIn( PainPackage ).FirstOrDefault( b => b.Number == number && b.Sounds.Count > 0 );

	/// <summary>CJ's own pain sounds.</summary>
	public List<string> PlayerPain => _playerPain ??= PainBank( 0 )?.Sounds.Select( s => GtaSaMount.ResourcePath( host.SoundPath( s ), ".vsnd" ) ).ToList() ?? new();
	List<string> _playerPain;

	SfxArchive.Bank Pick( string package, string model, bool female )
	{
		var banks = host.Sfx?.BanksIn( package ).Where( b => b.Sounds.Count > 0 ).ToList();
		if ( banks is null || banks.Count == 0 ) return null;

		// Same start for the same ped every time, then walk until the voice matches.
		var start = (int)(Hash( model ) % (uint)banks.Count);
		SfxArchive.Bank fallback = null;
		for ( var step = 0; step < Math.Min( banks.Count, 24 ); step++ )
		{
			var bank = banks[(start + step) % banks.Count];
			var isFemale = IsFemale( bank );
			if ( isFemale == female ) return bank;
			fallback ??= isFemale is null ? bank : null;
		}

		return fallback ?? banks[start];
	}

	bool? IsFemale( SfxArchive.Bank bank ) => _female.GetOrAdd( (bank.Package, bank.Number), _ =>
	{
		var pitches = new List<float>();
		foreach ( var sound in bank.Sounds.Take( 4 ) )
		{
			try
			{
				var pitch = VoicePitch.Estimate( host.Sfx.ReadPcm( sound ), sound.SampleRate );
				if ( pitch > 0 ) pitches.Add( pitch );
			}
			catch ( Exception ) { }
		}

		if ( pitches.Count == 0 ) return null;
		pitches.Sort();
		return pitches[pitches.Count / 2] > VoicePitch.FemaleAbove;
	} );

	static uint Hash( string s )
	{
		var h = 2166136261u;
		foreach ( var c in s.ToLowerInvariant() ) { h ^= c; h *= 16777619u; }
		return h;
	}
}
