using System;
using System.IO;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser;
using Wwiser = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorerCore.Unreal.BinaryConverters
{
    public class WwiseBank : ObjectBinary
    {
        public uint Unk1; //Game2
        public uint Unk2; //Game2
        public byte[] BnkFile = [];

        private Wwiser bank;

        // Keep the original bytes available for raw extraction and unmodified package saves.
        public Wwiser Bank
        {
            get
            {
                if (bank == null && BnkFile.Length > 0)
                {
                    using var stream = new MemoryStream(BnkFile, writable: false);
                    bank = WwiseBankParser.Deserialize(stream);
                }
                return bank;
            }
            set => bank = value;
        }

        public uint Id => Bank?.BKHD.SoundBankId ?? 0;
        public uint Version => Bank?.BKHD.BankGeneratorVersion ?? 0;
        public bool IsLegacyLE2(MEGame game) => game == MEGame.LE2 && Version == 38;

        protected override void Serialize(SerializingContainer sc)
        {
            if (!sc.Game.IsGame2() && !sc.Game.IsGame3())
            {
                throw new Exception($"WwiseBank is not a valid class for {sc.Game}!");
            }

            if (sc.Game.IsGame2())
            {
                sc.Serialize(ref Unk1);
                sc.Serialize(ref Unk2);
                if (Unk1 == 0 && Unk2 == 0)
                {
                    return; //not sure what's going on here
                }
            }

            if (sc.IsSaving && bank != null && !IsLegacyLE2(sc.Game))
            {
                using var stream = new MemoryStream();
                WwiseBankSerializer.Serialize(bank, stream);
                BnkFile = stream.ToArray();
            }
            sc.SerializeBulkData(ref BnkFile);
        }

        public static WwiseBank Create() => new();

        /// <summary>
        /// Utility method: Writes the raw bytes of a bank to an export's binary.
        /// </summary>
        /// <param name="bankData"></param>
        /// <param name="exp"></param>
        public static void WriteBankRaw(byte[] bankData, ExportEntry exp)
        {
            MemoryStream outStream = new MemoryStream((exp.Game == MEGame.LE2 ? 24 : 16) + bankData.Length); // This must exist or GetBuffer() will return the wrong size.

            if (exp.Game == MEGame.LE2)
            {
                // Write Bulk Data header
                outStream.WriteInt32(0x1); // Unknown
                outStream.WriteInt32(0x1); // Unknown
            }

            // Write Bulk Data header
            outStream.WriteInt32(0); // Local
            outStream.WriteInt32((int)bankData.Length); // Compressed size
            outStream.WriteInt32((int)bankData.Length); // Decompressed size
            outStream.WriteInt32(0); // Data offset - this is not external so this is not used

            outStream.Write(bankData);
            exp.WriteBinary(outStream.GetBuffer());
        }
    }
}
