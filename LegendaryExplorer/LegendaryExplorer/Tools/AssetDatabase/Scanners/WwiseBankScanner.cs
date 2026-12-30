using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.AssetDatabase.Scanners
{
    internal class WwiseBankScanner : AssetScanner
    {
        private const int DidxEntrySize = 12;
        private const uint LegacyHircMaxVersion = 48;
        private const uint HircTypeSound = 2;
        private const uint HircTypeEvent = 4;

        public override void ScanExport(ExportScanInfo e, ConcurrentAssetDB db, AssetDBScanOptions options)
        {
            if (e.IsDefault || e.ClassName != "WwiseBank") return;
            var record = db.GeneratedWwiseBanks.GetOrAdd(e.AssetKey, static (_, export) => new WwiseBankRecord(export.InstancedFullPath), e.Export);
            lock (record)
            {
                if (db.AddUsage(record.Usages, new WwiseBankUsage(e.FileKey, e.Export.UIndex, e.IsDlc, e.IsMod)))
                {
                    ReadContents(record, e.Export.GetBinaryData<WwiseBank>().BnkFile);
                }
            }
        }

        /// <summary>
        /// Reads bank metadata from chunk and HIRC item headers to avoid full bank parsing during DB scans.
        /// </summary>
        internal static void ReadContents(WwiseBankRecord record, ReadOnlySpan<byte> bank)
        {
            record.DataSize = bank.Length;
            record.BankID = 0;
            record.Version = 0;
            record.SoundCount = 0;
            record.EmbeddedMediaCount = 0;
            var events = new List<uint>();

            while (TryReadChunk(ref bank, out ReadOnlySpan<byte> tag, out ReadOnlySpan<byte> chunk))
            {
                if (tag.SequenceEqual("BKHD"u8) && chunk.Length >= 8)
                {
                    record.Version = BinaryPrimitives.ReadUInt32LittleEndian(chunk);
                    record.BankID = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                }
                else if (tag.SequenceEqual("DIDX"u8))
                {
                    record.EmbeddedMediaCount = chunk.Length / DidxEntrySize;
                }
                else if (tag.SequenceEqual("HIRC"u8) && chunk.Length >= 4)
                {
                    ReadOnlySpan<byte> items = chunk[4..]; // skip item count
                    bool useLegacyTypeWidth = record.Version <= LegacyHircMaxVersion;
                    while (TryReadHircItem(ref items, useLegacyTypeWidth, out uint type, out ReadOnlySpan<byte> item))
                    {
                        if (type == HircTypeSound)
                            record.SoundCount++;
                        else if (type == HircTypeEvent && item.Length >= 4)
                            events.Add(BinaryPrimitives.ReadUInt32LittleEndian(item));
                    }
                }
            }

            record.EventIDs = events.ToArray();
        }

        private static bool TryReadChunk(ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> tag, out ReadOnlySpan<byte> contents)
        {
            tag = default;
            contents = default;
            if (data.Length < 8) return false;
            tag = data[..4];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            data = data[8..];
            if (size > (uint)data.Length) return false;
            contents = data[..(int)size];
            data = data[(int)size..];
            return true;
        }

        private static bool TryReadHircItem(ref ReadOnlySpan<byte> data, bool useLegacyTypeWidth, out uint type, out ReadOnlySpan<byte> contents)
        {
            type = 0;
            contents = default;
            int typeSize = useLegacyTypeWidth ? 4 : 1;
            if (data.Length < typeSize + 4) return false;
            type = useLegacyTypeWidth ? BinaryPrimitives.ReadUInt32LittleEndian(data) : data[0];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[typeSize..]);
            data = data[(typeSize + 4)..];
            if (size > (uint)data.Length) return false;
            contents = data[..(int)size];
            data = data[(int)size..];
            return true;
        }
    }
}
