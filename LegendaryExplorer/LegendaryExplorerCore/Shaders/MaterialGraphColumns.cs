using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LegendaryExplorerCore.Shaders;

/// <summary>Routes a block's packed fields into streams that are compressed together by field and class.</summary>
internal static class MaterialGraphColumns
{
    // Values are part of the column format.
    internal enum Field : byte
    {
        NameCount, NameString, ImportCount, ImportPackageFile, ImportPackageFileNumber, ImportClass, ImportClassNumber,
        ImportOuter, ImportName, ImportNameNumber, ExportCount, ExportClass, ExportParent, ExportDescriptor, ExportName,
        ExportArchetype, ExportSuper, ExportFlags, ExportTail, ExportOpaque, CollectionShape, PropertyKind, PropertyField,
        PropertyNameNumber, PropertyStaticIndex, PropertyType, PropertyNameValue, PropertyNameValueNumber, PropertyInlineName,
        PropertyInt, PropertyFloat, PropertyReference, PropertyByte, PropertyString, PropertyGuid, PropertyColor, PropertyMask,
        PropertyCount, PropertyBlob
    }

    internal readonly record struct Channel(Field Field, string ClassName);

    internal sealed record Block(Dictionary<Channel, byte[]> Columns);

    internal sealed class Writer : IDisposable
    {
        private readonly Dictionary<Channel, BinaryWriter> columns = [];

        internal BinaryWriter For(Field field, string className = null)
        {
            var channel = new Channel(field, className ?? "");
            if (!columns.TryGetValue(channel, out var writer))
            {
                writer = new BinaryWriter(new MemoryStream());
                columns.Add(channel, writer);
            }
            return writer;
        }

        internal Block Finish() => new(columns.Where(pair => pair.Value.BaseStream.Length != 0)
            .ToDictionary(pair => pair.Key, pair => ((MemoryStream)pair.Value.BaseStream).ToArray()));

        public void Dispose()
        {
            foreach (var writer in columns.Values) writer.Dispose();
        }
    }

    internal sealed class Reader(IReadOnlyDictionary<Channel, ArraySegment<byte>> columns) : IDisposable
    {
        private readonly Dictionary<Channel, BinaryReader> opened = [];

        internal BinaryReader For(Field field, string className = null)
        {
            var channel = new Channel(field, className ?? "");
            if (!opened.TryGetValue(channel, out var reader))
            {
                columns.TryGetValue(channel, out ArraySegment<byte> data);
                reader = new BinaryReader(new MemoryStream(data.Array ?? [], data.Offset, data.Count, writable: false));
                opened.Add(channel, reader);
            }
            return reader;
        }

        public void Dispose()
        {
            foreach (var reader in opened.Values) reader.Dispose();
        }
    }

    // Each directory channel lists the blocks that supply data to it. Their bytes follow in the same
    // channel-major order, which preserves a separate compression history per field.
    internal static byte[] Encode(IReadOnlyList<Block> blocks)
    {
        Channel[] channels = blocks.SelectMany(block => block.Columns.Keys).Distinct()
            .OrderBy(channel => channel.Field).ThenBy(channel => channel.ClassName, StringComparer.Ordinal).ToArray();
        var channelIds = channels.Select((channel, id) => (channel, id)).ToDictionary(pair => pair.channel, pair => pair.id);

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write7BitEncodedInt(blocks.Count);
        writer.Write7BitEncodedInt(channels.Length);
        foreach (Channel channel in channels)
        {
            writer.Write((byte)channel.Field);
            writer.Write(channel.ClassName);
        }

        var columnData = new List<(int Block, byte[] Data)>[channels.Length];
        for (int i = 0; i < columnData.Length; i++) columnData[i] = new();
        for (int i = 0; i < blocks.Count; i++)
        {
            foreach (var (channel, data) in blocks[i].Columns)
                columnData[channelIds[channel]].Add((i, data));
        }
        foreach (var parts in columnData)
        {
            writer.Write7BitEncodedInt(parts.Count);
            int nextBlock = 0;
            foreach (var (block, _) in parts)
            {
                writer.Write7BitEncodedInt(block - nextBlock);
                nextBlock = block + 1;
            }
        }
        // Keeping lengths together gives the encoder a separate history for the memberships.
        foreach (var parts in columnData)
            foreach (var (_, data) in parts)
                writer.Write7BitEncodedInt(data.Length);
        foreach (var parts in columnData)
            foreach (var (_, data) in parts)
                writer.Write(data);
        return stream.ToArray();
    }

    /// <summary>Returns each block's slices of the encoded columns.</summary>
    internal static Dictionary<Channel, ArraySegment<byte>>[] Decode(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data, writable: false));
        var blocks = new Dictionary<Channel, ArraySegment<byte>>[reader.Read7BitEncodedInt()];
        for (int i = 0; i < blocks.Length; i++) blocks[i] = [];
        var channels = new Channel[reader.Read7BitEncodedInt()];
        for (int i = 0; i < channels.Length; i++) channels[i] = new Channel((Field)reader.ReadByte(), reader.ReadString());

        var members = new int[channels.Length][];
        for (int i = 0; i < channels.Length; i++)
        {
            members[i] = new int[reader.Read7BitEncodedInt()];
            int nextBlock = 0;
            for (int j = 0; j < members[i].Length; j++)
                nextBlock = (members[i][j] = nextBlock + reader.Read7BitEncodedInt()) + 1;
        }
        var lengths = new int[channels.Length][];
        for (int i = 0; i < channels.Length; i++)
        {
            lengths[i] = new int[members[i].Length];
            for (int j = 0; j < lengths[i].Length; j++) lengths[i][j] = reader.Read7BitEncodedInt();
        }

        int offset = (int)reader.BaseStream.Position;
        for (int i = 0; i < channels.Length; i++)
        {
            for (int j = 0; j < members[i].Length; j++)
            {
                blocks[members[i][j]].Add(channels[i], new ArraySegment<byte>(data, offset, lengths[i][j]));
                offset += lengths[i][j];
            }
        }
        return blocks;
    }
}
