using System.Text;

namespace GtaSa.Formats;

/// <summary>
/// San Andreas sound effect packages (audio/SFX/GENRL, PAIN_A, SPC_GA, ...).
///
/// audio/CONFIG/PakFiles.dat   package names, 52 bytes each
/// audio/CONFIG/BankLkup.dat   one 12 byte entry per bank: uint8 package, uint8[3] pad, uint32 offset, uint32 size
///
/// A bank at its offset:
///   uint16 sound count, uint16 pad
///   400 x { uint32 offset into the data, int32 loop offset, uint16 sample rate, int16 headroom }
///   sound data: 16-bit signed mono PCM, starting right after the 4804 byte header
/// </summary>
public sealed class SfxArchive
{
	const int SlotCount = 400;
	const int HeaderSize = 4 + SlotCount * 12;

	public readonly record struct Sound( int Package, int Bank, int Index, long Offset, int Length, int SampleRate, int LoopOffset );

	public sealed class Bank
	{
		public int Package;
		/// <summary>Bank number inside its package.</summary>
		public int Number;
		public List<Sound> Sounds = new();
	}

	public List<string> Packages { get; } = new();
	public List<Bank> Banks { get; } = new();

	readonly Func<int, Stream> _openPackage;

	SfxArchive( Func<int, Stream> openPackage ) => _openPackage = openPackage;

	/// <summary>
	/// <paramref name="openPackage"/> opens audio/SFX/&lt;package&gt; by package index, or returns null if missing.
	/// </summary>
	public static SfxArchive Read( byte[] pakFiles, byte[] bankLookup, Func<string, Func<Stream>> resolvePackage )
	{
		var names = new List<string>();
		for ( var i = 0; i + 52 <= pakFiles.Length; i += 52 )
		{
			var span = pakFiles.AsSpan( i, 52 );
			var end = span.IndexOf( (byte)0 );
			names.Add( Encoding.ASCII.GetString( span[..(end < 0 ? 52 : end)] ).Trim() );
		}

		var openers = names.Select( resolvePackage ).ToArray();
		var archive = new SfxArchive( i => i >= 0 && i < openers.Length && openers[i] is not null ? openers[i]() : null );
		archive.Packages.AddRange( names );

		var perPackage = new int[names.Count];
		var headers = new byte[HeaderSize];

		var streams = new Dictionary<int, Stream>();
		try
		{
			for ( var e = 0; e + 12 <= bankLookup.Length; e += 12 )
			{
				var package = bankLookup[e];
				var offset = BitConverter.ToUInt32( bankLookup, e + 4 );
				var size = BitConverter.ToUInt32( bankLookup, e + 8 );
				if ( package >= names.Count ) continue;

				var bank = new Bank { Package = package, Number = perPackage[package]++ };
				archive.Banks.Add( bank );

				if ( !streams.TryGetValue( package, out var stream ) )
					streams[package] = stream = archive._openPackage( package );
				if ( stream is null || offset + HeaderSize > stream.Length ) continue;

				stream.Seek( offset, SeekOrigin.Begin );
				stream.ReadExactly( headers, 0, HeaderSize );

				var count = Math.Min( (int)BitConverter.ToUInt16( headers, 0 ), SlotCount );
				var dataStart = offset + HeaderSize;
				var dataSize = (long)size;
				if ( dataStart + dataSize > stream.Length ) dataSize = stream.Length - dataStart;

				for ( var s = 0; s < count; s++ )
				{
					var o = 4 + s * 12;
					var start = BitConverter.ToUInt32( headers, o );
					var loop = BitConverter.ToInt32( headers, o + 4 );
					var rate = BitConverter.ToUInt16( headers, o + 8 );
					var next = s + 1 < count ? BitConverter.ToUInt32( headers, o + 12 ) : dataSize;

					var length = (long)next - start;
					if ( start >= dataSize || length <= 0 || length > 16 * 1024 * 1024 || rate == 0 ) continue;

					bank.Sounds.Add( new Sound( package, bank.Number, s, dataStart + start, (int)length & ~1, rate, loop ) );
				}
			}
		}
		finally
		{
			foreach ( var s in streams.Values ) s?.Dispose();
		}

		return archive;
	}

	/// <summary>The raw 16-bit PCM of a sound.</summary>
	public byte[] ReadPcm( Sound sound )
	{
		using var stream = _openPackage( sound.Package ) ?? throw new FileNotFoundException( Packages[sound.Package] );
		var data = new byte[sound.Length];
		stream.Seek( sound.Offset, SeekOrigin.Begin );
		stream.ReadExactly( data, 0, data.Length );
		return data;
	}

	public IEnumerable<Bank> BanksIn( string package )
	{
		var index = Packages.FindIndex( p => p.Equals( package, StringComparison.OrdinalIgnoreCase ) );
		return index < 0 ? Enumerable.Empty<Bank>() : Banks.Where( b => b.Package == index );
	}
}

/// <summary>
/// Guesses whether a bank of speech is a male or female voice from its pitch. The game keeps the
/// voice-to-ped table inside its executable, so this is how NPCs get a voice that fits them.
/// </summary>
public static class VoicePitch
{
	/// <summary>Median fundamental frequency in Hz over the voiced parts, or 0 if nothing was voiced.</summary>
	public static float Estimate( ReadOnlySpan<byte> pcm16, int rate )
	{
		var samples = new float[pcm16.Length / 2];
		for ( var i = 0; i < samples.Length; i++ )
			samples[i] = BitConverter.ToInt16( pcm16.Slice( i * 2, 2 ) ) / 32768f;

		var window = rate * 40 / 1000;
		var hop = rate * 20 / 1000;
		var minLag = rate / 350;
		var maxLag = rate / 70;
		if ( window <= maxLag || samples.Length < window ) return 0;

		var found = new List<float>();
		for ( var start = 0; start + window + maxLag < samples.Length; start += hop )
		{
			double energy = 0;
			for ( var i = 0; i < window; i++ ) energy += samples[start + i] * samples[start + i];
			if ( energy / window < 0.0004 ) continue; // silence

			var bestLag = 0;
			var best = 0.0;
			for ( var lag = minLag; lag <= maxLag; lag++ )
			{
				double sum = 0, e2 = 0;
				for ( var i = 0; i < window; i++ )
				{
					sum += samples[start + i] * samples[start + i + lag];
					e2 += samples[start + i + lag] * samples[start + i + lag];
				}
				var corr = sum / Math.Sqrt( energy * e2 + 1e-12 );
				if ( corr > best ) { best = corr; bestLag = lag; }
			}

			if ( best > 0.6 && bestLag > 0 ) found.Add( (float)rate / bestLag );
		}

		if ( found.Count == 0 ) return 0;
		found.Sort();
		return found[found.Count / 2];
	}

	public const float FemaleAbove = 165f;
}
