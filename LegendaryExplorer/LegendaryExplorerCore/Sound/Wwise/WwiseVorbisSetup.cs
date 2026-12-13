using System;
using System.IO;
using System.Security.Cryptography;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Compacts the bundled libvorbis quality 4 setup for the LE2/LE3 Wwise decoder.</summary>
internal static class WwiseVorbisSetup
{
    // Wwise allocates decoder memory before reading the setup. Sizes are in bytes for
    // the 32/64-bit decoders and depend on the codebooks, not on the audio duration.
    internal readonly record struct Profile(int Alloc32, int Alloc64, int CodebookEndBit,
        int ShortFloorBits, int LongFloorBits, int ResidueBits);

    internal static Profile GetProfile(int rate, int channels) => (rate, channels) switch
    {
        (16000 or 22050 or 24000, 1 or 6) => new(17692, 18116, 24829, 165, 320, 230),
        (16000 or 22050 or 24000, 2) => new(13076, 13492, 26746, 165, 320, 222),
        (32000 or 36000 or 44100 or 48000, 1 or 6) => new(18180, 18636, 26288, 236, 474, 198),
        (32000 or 36000 or 44100 or 48000, 2) => new(16080, 16560, 31642, 236, 474, 230),
        _ => throw new NotSupportedException("LE WEM encoding supports mono, stereo or 5.1 at 16000, 22050, 24000, 32000, 36000, 44100 or 48000 Hz.")
    };

    // Compare the entire setup, including all codebook definitions, before using the
    // fixed field lengths and aoTuV 6.03 indices below. These are the SHA-256 digests
    // of the standard Vorbis setup packets recovered with ww2ogg from build 7110.
    private static string ExpectedSetup(int rate, int channels) => (rate, channels) switch
    {
        (24000, 1) => "7a31ecc4b77f9eb4de6042684463e736522e00ad387e0f1d036be3d8aad7a932",
        (24000, 2) => "bea19267e385264534fcf295be0db7d7530614d4d6fbf9789711e7fdf39e21b1",
        (32000, 1) => "29ae0bd5ac441a4aa86b50899f32a3be0e1056af05e37907f70e4637b5723ee7",
        (32000, 2) => "85722f924a18ca80c4a5a0f5d3799ca9425be7fc8a865e44fa391fad31a5dd5b",
        (44100, 1) => "3eb0da8a96d6af3bc8260e5035e6995c81b1c0a9b3aa5ed9ea1259145a8d37f5",
        (44100, 2) => "c78c66705db7c05f24fa2a4058a0ae8e3f44bd9f0494ee826082dde7d7ade837",
        (48000, 1) => "d1426fa29c4c9a432eeced27217e10e924e81ec7ed7731c09021eed5aa5a6bf4",
        (48000, 2) => "a57796452fc2b0efb6f283f224b71005878a4452773f0e4e53b07f1015786576",
        _ => throw new NotSupportedException()
    };

    internal static byte[] Pack(ReadOnlySpan<byte> setup, int rate, int channels)
    {
        var profile = GetProfile(rate, channels);
        // Wwise 7110 uses the same setup within each of these rate groups.
        if (rate is 16000 or 22050) rate = 24000;
        if (rate == 36000) rate = 32000;
        if (channels == 6) channels = 1;
        if (Convert.ToHexStringLower(SHA256.HashData(setup)) != ExpectedSetup(rate, channels))
            throw new InvalidDataException("Unexpected Vorbis setup. Use the bundled x64 Vorbis libraries.");

        ReadOnlySpan<ushort> floorBooks = rate == 24000
            ? [6, 7, 0, 1, 2, 3, 4, 5, 17, 18, 19, 8, 9, 10, 11, 12, 13, 14, 15, 16]
            : [38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76];
        ReadOnlySpan<ushort> residueBooks = (rate, channels) switch
        {
            (24000, 1) => [122, 109, 110, 111, 112, 113, 114, 115, 116, 117, 118, 119, 120, 121, 108],
            (24000, 2) => [342, 330, 331, 332, 333, 334, 335, 336, 337, 338, 339, 340, 341, 329],
            (_, 1) => [224, 214, 215, 216, 217, 218, 219, 220, 221, 222, 223, 213],
            _ => [430, 417, 418, 419, 420, 421, 422, 423, 424, 425, 426, 427, 428, 429, 416]
        };

        // Vorbis packs least-significant bit first. Omit the packet signature and
        // substitute 10-bit shared codebook IDs for the inline codebooks.
        byte[] packed = new byte[256];
        int position = 0;
        Write(floorBooks.Length + residueBooks.Length - 1, 8);
        foreach (ushort id in floorBooks) Write(id, 10);
        foreach (ushort id in residueBooks) Write(id, 10);

        int source = profile.CodebookEndBit;
        Copy(setup, 22, 6); // implicit time transform, then floor count
        Copy(setup, 16, profile.ShortFloorBits); // implicit floor type 1
        Copy(setup, 16, profile.LongFloorBits);

        Copy(setup, 0, 6); // residue count
        for (int i = 0; i < 2; i++)
        {
            Copy(setup, 0, 2); // residue type shrinks from 16 bits to 2
            Copy(setup, 14, profile.ResidueBits);
        }

        Copy(setup, 0, 6); // mapping count
        for (int i = 0; i < 2; i++)
            Copy(setup, 16, channels == 1 ? 28 : 38); // implicit mapping type 0

        Copy(setup, 0, 6); // mode count
        for (int i = 0; i < 2; i++)
        {
            Copy(setup, 0, 1); // block flag
            Copy(setup, 32, 8); // implicit window and transform types, then mapping index
        }
        // The trailing Vorbis framing bit is omitted.
        return packed[..((position + 7) / 8)];

        void Copy(ReadOnlySpan<byte> input, int skip, int count)
        {
            source += skip;
            for (int i = 0; i < count; i++, source++)
                Write(input[source / 8] >> (source % 8), 1);
        }

        void Write(int value, int bits)
        {
            for (int i = 0; i < bits; i++, position++)
                packed[position / 8] |= (byte)(((value >> i) & 1) << (position % 8));
        }
    }
}
