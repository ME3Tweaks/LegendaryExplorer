using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using LegendaryExplorerCore.Gammtek.IO;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using static LegendaryExplorerCore.Unreal.UnrealFlags;
using Field = LegendaryExplorerCore.Shaders.MaterialGraphColumns.Field;

namespace LegendaryExplorerCore.Shaders;

/// <summary>Encodes the tables and graph properties without writing an Unreal package.</summary>
internal static class MaterialGraphPayload
{
    private const int ExportTailOffset = ExportEntry.OFFSET_DataOffset + sizeof(int);
    private const int DefaultExportHeaderLength = 68;
    private const ulong DefaultObjectFlags = (ulong)(EObjectFlags.LoadForClient | EObjectFlags.LoadForServer | EObjectFlags.LoadForEdit);
    private const ulong PublicFlag = (ulong)EObjectFlags.Public;

    // The low bits of the packed object instance number describe fields that differ from the
    // graph defaults. Native file offsets and size fields are rebuilt by ExportEntry.
    private const int Public = 1;
    private const int ExtendedHeader = 2;
    private const int RawData = 4;
    private const int AbsoluteParent = 8;
    private const int ExplicitName = 16;
    private const int FeatureBits = 5;

    private static readonly Field[] ImportFields =
    [
        Field.ImportPackageFile, Field.ImportPackageFileNumber, Field.ImportClass, Field.ImportClassNumber,
        Field.ImportOuter, Field.ImportName, Field.ImportNameNumber
    ];

    internal static MaterialGraphColumns.Block Encode(IMEPackage package)
    {
        using var columns = new MaterialGraphColumns.Writer();
        columns.For(Field.NameCount).Write7BitEncodedInt(package.NameCount);
        BinaryWriter names = columns.For(Field.NameString);
        foreach (string name in package.Names) names.Write(name);

        columns.For(Field.ImportCount).Write7BitEncodedInt(package.ImportCount);
        foreach (ImportEntry import in package.Imports)
        {
            byte[] header = import.GenerateHeader();
            for (int i = 0; i < ImportFields.Length; i++)
                WriteSigned(columns.For(ImportFields[i]), BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(i * sizeof(int))));
        }

        columns.For(Field.ExportCount).Write7BitEncodedInt(package.ExportCount);
        var previousByClass = new Dictionary<int, (int Number, int Archetype)>();
        foreach (ExportEntry export in package.Exports)
        {
            byte[] header = export.GenerateHeader();
            ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(ExportEntry.OFFSET_ObjectFlags));
            var tail = header.AsSpan(ExportTailOffset);
            int features = (flags & PublicFlag) == 0 ? 0 : Public;
            if (export.idxSuperClass != 0 || (flags & ~PublicFlag) != DefaultObjectFlags || header.Length != DefaultExportHeaderLength ||
                tail.ContainsAnyExcept((byte)0))
                features |= ExtendedHeader;

            PropertyCollection properties = GetCanonicalProperties(export);
            if (properties == null) features |= RawData;
            int parent = export.idxLink;
            if (parent < 0 || parent >= export.UIndex) features |= AbsoluteParent;
            int name = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(ExportEntry.OFFSET_idxObjectName));
            string className = GetImportClassName(package, export.idxClass);
            if (className == null || name != package.findName(className)) features |= ExplicitName;

            var previous = previousByClass.GetValueOrDefault(export.idxClass);
            long numberDelta = (long)export.indexValue - previous.Number;
            WriteSigned(columns.For(Field.ExportClass), export.idxClass);
            WriteSigned(columns.For(Field.ExportParent), parent == 0 || (features & AbsoluteParent) != 0 ? parent : export.UIndex - parent);
            columns.For(Field.ExportDescriptor).Write7BitEncodedInt64((((numberDelta << 1) ^ (numberDelta >> 63)) << FeatureBits) | features);
            if ((features & ExplicitName) != 0) columns.For(Field.ExportName).Write7BitEncodedInt(name);
            WriteSigned(columns.For(Field.ExportArchetype), unchecked(export.idxArchetype - previous.Archetype));
            previousByClass[export.idxClass] = (export.indexValue, export.idxArchetype);
            if ((features & ExtendedHeader) != 0)
            {
                WriteSigned(columns.For(Field.ExportSuper), export.idxSuperClass);
                columns.For(Field.ExportFlags).Write(flags);
                WriteBytes(columns.For(Field.ExportTail), tail);
            }

            if (properties == null) WriteBytes(columns.For(Field.ExportOpaque), export.DataReadOnly);
            else MaterialGraphPropertyCodec.Write(columns, properties, package, export.UIndex, className);
        }
        return columns.Finish();
    }

    private static string GetImportClassName(IMEPackage package, int classIndex) =>
        (package.GetEntry(classIndex) as ImportEntry)?.ObjectName.Name;

    private static PropertyCollection GetCanonicalProperties(ExportEntry export)
    {
        if (export.IsClass || export.DataSize < sizeof(int) || export.GetPropertyStart() != sizeof(int) ||
            BinaryPrimitives.ReadInt32LittleEndian(export.DataReadOnly) != 0) return null;
        var properties = export.GetProperties();
        if (properties.EndOffset != export.DataSize || !MaterialGraphPropertyCodec.CanEncode(properties)) return null;

        // Round-trip unfamiliar native layouts as an opaque export rather than dropping bytes.
        using var bytes = new MemoryStream();
        using var writer = new EndianWriter(bytes);
        properties.WriteTo(writer, export.FileRef);
        return bytes.GetBuffer().AsSpan(0, (int)bytes.Length).SequenceEqual(export.DataReadOnly[sizeof(int)..])
            ? properties
            : null;
    }

    internal static IMEPackage Decode(MaterialGraphColumns.Reader columns, string sourcePackage, MEGame game = MEGame.LE3)
    {
        IMEPackage package = MEPackageHandler.CreateMemoryEmptyPackage(sourcePackage + ".pcc", game);
        try
        {
            int nameCount = columns.For(Field.NameCount).Read7BitEncodedInt();
            BinaryReader names = columns.For(Field.NameString);
            for (int i = 0; i < nameCount; i++) package.FindNameOrAdd(names.ReadString());

            int importCount = columns.For(Field.ImportCount).Read7BitEncodedInt();
            for (int i = 0; i < importCount; i++)
            {
                var header = new byte[ImportEntry.HeaderLength];
                for (int j = 0; j < ImportFields.Length; j++)
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(j * sizeof(int)), ReadSigned(columns.For(ImportFields[j])));
                package.AddImport(new ImportEntry(package) { Header = header });
            }

            int exportCount = columns.For(Field.ExportCount).Read7BitEncodedInt();
            var previousByClass = new Dictionary<int, (int Number, int Archetype)>();
            for (int i = 1; i <= exportCount; i++)
            {
                int classIndex = ReadSigned(columns.For(Field.ExportClass));
                string className = GetImportClassName(package, classIndex);
                int parent = ReadSigned(columns.For(Field.ExportParent));
                long numbered = columns.For(Field.ExportDescriptor).Read7BitEncodedInt64();
                int features = (int)numbered & ((1 << FeatureBits) - 1);
                int nameIndex = (features & ExplicitName) != 0
                    ? columns.For(Field.ExportName).Read7BitEncodedInt()
                    : package.findName(className);
                var previous = previousByClass.GetValueOrDefault(classIndex);
                long delta = numbered >> FeatureBits;
                int number = (int)(previous.Number + ((delta >> 1) ^ -(delta & 1)));
                int archetype = unchecked(previous.Archetype + ReadSigned(columns.For(Field.ExportArchetype)));
                previousByClass[classIndex] = (number, archetype);
                int superIndex = 0;
                ulong flags = DefaultObjectFlags | ((features & Public) != 0 ? PublicFlag : 0);
                var header = new byte[DefaultExportHeaderLength];
                if ((features & ExtendedHeader) != 0)
                {
                    superIndex = ReadSigned(columns.For(Field.ExportSuper));
                    flags = columns.For(Field.ExportFlags).ReadUInt64();
                    byte[] tail = ReadBytes(columns.For(Field.ExportTail));
                    header = new byte[ExportTailOffset + tail.Length];
                    tail.CopyTo(header, ExportTailOffset);
                }
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(ExportEntry.OFFSET_idxClass), classIndex);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(ExportEntry.OFFSET_idxSuperClass), superIndex);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(ExportEntry.OFFSET_idxLink),
                    parent == 0 || (features & AbsoluteParent) != 0 ? parent : i - parent);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(ExportEntry.OFFSET_idxObjectName), nameIndex);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(ExportEntry.OFFSET_indexValue), number);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(ExportEntry.OFFSET_idxArchetype), archetype);
                BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(ExportEntry.OFFSET_ObjectFlags), flags);

                ExportEntry export;
                if ((features & RawData) != 0)
                {
                    export = new ExportEntry(package, header, isClass: true) { Data = ReadBytes(columns.For(Field.ExportOpaque)) };
                }
                else
                {
                    export = new ExportEntry(package, header, properties: MaterialGraphPropertyCodec.Read(columns, package, i, className));
                }
                package.AddExport(export);
            }
            package.IsModified = false;
            return package;
        }
        catch
        {
            package.Dispose();
            throw;
        }
    }

    private static void WriteBytes(BinaryWriter writer, ReadOnlySpan<byte> bytes)
    {
        writer.Write7BitEncodedInt(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] ReadBytes(BinaryReader reader) => reader.ReadBytes(reader.Read7BitEncodedInt());

    private static void WriteSigned(BinaryWriter writer, int value) =>
        writer.Write7BitEncodedInt(unchecked((value << 1) ^ (value >> 31)));

    private static int ReadSigned(BinaryReader reader)
    {
        uint packed = unchecked((uint)reader.Read7BitEncodedInt());
        return (int)(packed >> 1) ^ -((int)packed & 1);
    }
}
