using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using static LegendaryExplorerCore.Shaders.MaterialGraphColumns;

namespace LegendaryExplorerCore.Shaders;

/// <summary>
/// Stores graph properties in their authored order. Values use local name table indices and signed
/// object indices. Native property sizes, type names and terminators are reconstructed by LEC.
/// </summary>
internal static class MaterialGraphPropertyCodec
{
    private const byte HasNameNumber = 0x40;
    private const byte HasStaticArrayIndex = 0x80;

    // Stored values are part of the archive format.
    private enum Kind : byte
    {
        None, False, True, Int, Float, Object, Interface, Component, Name, Byte, BioMask, Enum, String,
        StringRef, Delegate, Struct, Guid, LinearColor, Color, Vector, Vector2D, ByteBlob,
        ObjectArray, NameArray, EnumArray, StructArray, BoolArray, StringArray, FloatArray, ByteArray,
        StringRefArray, IntArray, ExpressionReference, ExpressionMask, Unsupported = 0x3f
    }

    internal static bool CanEncode(PropertyCollection properties) => properties.All(CanEncode);

    private static bool CanEncode(Property property) => GetKind(property) != Kind.Unsupported && property switch
    {
        StrProperty text => text.Value != null,
        StructProperty structure => structure.IsImmutable == structure.Properties.IsImmutable && CanEncode(structure.Properties),
        ImmutableByteArrayProperty bytes => bytes.Bytes != null,
        ArrayPropertyBase array => array.Properties.All(item => item.Name.Name == null && item.Name.Number == 0 &&
            item.StaticArrayIndex == 0 && item is not ObjectProperty { InternalPropType: not PropertyType.ObjectProperty } &&
            CanEncode(item)),
        _ => true
    };

    private readonly record struct PropertyWriter(Writer Columns, IMEPackage Package, int OwningExportIndex, string ClassName)
    {
        public BinaryWriter For(Field field) => Columns.For(field, ClassName);
    }

    private readonly record struct PropertyReader(Reader Columns, IMEPackage Package, int OwningExportIndex, string ClassName)
    {
        public BinaryReader For(Field field) => Columns.For(field, ClassName);
    }

    internal static void Write(Writer writer, PropertyCollection properties, IMEPackage package, int owningExportIndex, string className) =>
        WriteCollection(new PropertyWriter(writer, package, owningExportIndex, className), properties);

    internal static PropertyCollection Read(Reader reader, IMEPackage package, int owningExportIndex, string className) =>
        ReadCollection(new PropertyReader(reader, package, owningExportIndex, className));

    private static void WriteCollection(PropertyWriter writer, PropertyCollection properties)
    {
        writer.For(Field.CollectionShape).Write7BitEncodedInt((properties.Count << 1) | (properties.IsImmutable ? 1 : 0));
        foreach (Property property in properties)
        {
            Kind kind = GetKind(property);
            byte header = (byte)kind;
            if (property.Name.Number != 0) header |= HasNameNumber;
            if (property.StaticArrayIndex != 0) header |= HasStaticArrayIndex;
            writer.For(Field.PropertyKind).Write(header);
            WriteName(writer, Field.PropertyField, property.Name.Name);
            if (property.Name.Number != 0) writer.For(Field.PropertyNameNumber).Write7BitEncodedInt(property.Name.Number);
            if (property.StaticArrayIndex != 0) writer.For(Field.PropertyStaticIndex).Write7BitEncodedInt(property.StaticArrayIndex);
            WriteValue(writer, property, kind);
        }
    }

    private static PropertyCollection ReadCollection(PropertyReader reader)
    {
        int shape = reader.For(Field.CollectionShape).Read7BitEncodedInt();
        int count = shape >> 1;
        var properties = new PropertyCollection { Capacity = count, IsImmutable = (shape & 1) != 0 };
        for (int i = 0; i < count; i++)
        {
            byte header = reader.For(Field.PropertyKind).ReadByte();
            var kind = (Kind)(header & ~(HasNameNumber | HasStaticArrayIndex));
            string name = ReadName(reader, Field.PropertyField);
            int nameNumber = (header & HasNameNumber) != 0 ? reader.For(Field.PropertyNameNumber).Read7BitEncodedInt() : 0;
            int staticIndex = (header & HasStaticArrayIndex) != 0 ? reader.For(Field.PropertyStaticIndex).Read7BitEncodedInt() : 0;
            Property property = ReadValue(reader, kind);
            property.Name = new NameReference(name, nameNumber);
            property.StaticArrayIndex = staticIndex;
            properties.Add(property);
        }
        return properties;
    }

    private static Kind GetKind(Property property) => property switch
    {
        NoneProperty => Kind.None,
        BoolProperty boolean => boolean.Value ? Kind.True : Kind.False,
        IntProperty => Kind.Int,
        FloatProperty => Kind.Float,
        ObjectProperty { InternalPropType: PropertyType.InterfaceProperty } => Kind.Interface,
        ObjectProperty { InternalPropType: PropertyType.ComponentProperty } => Kind.Component,
        ObjectProperty => Kind.Object,
        NameProperty => Kind.Name,
        ByteProperty => Kind.Byte,
        BioMask4Property => Kind.BioMask,
        EnumProperty => Kind.Enum,
        StrProperty => Kind.String,
        StringRefProperty => Kind.StringRef,
        DelegateProperty => Kind.Delegate,
        StructProperty value => GetStructKind(value),
        ImmutableByteArrayProperty => Kind.ByteBlob,
        ArrayProperty<ObjectProperty> => Kind.ObjectArray,
        ArrayProperty<NameProperty> => Kind.NameArray,
        ArrayProperty<EnumProperty> => Kind.EnumArray,
        ArrayProperty<StructProperty> => Kind.StructArray,
        ArrayProperty<BoolProperty> => Kind.BoolArray,
        ArrayProperty<StrProperty> => Kind.StringArray,
        ArrayProperty<FloatProperty> => Kind.FloatArray,
        ArrayProperty<ByteProperty> => Kind.ByteArray,
        ArrayProperty<StringRefProperty> => Kind.StringRefArray,
        ArrayProperty<IntProperty> => Kind.IntArray,
        _ => Kind.Unsupported
    };

    private static readonly string[] GuidFields = ["A", "B", "C", "D"];
    private static readonly string[] LinearColorFields = ["R", "G", "B", "A"];
    private static readonly string[] ColorFields = ["B", "G", "R", "A"];
    private static readonly string[] VectorFields = ["X", "Y", "Z"];
    private static readonly string[] Vector2DFields = ["X", "Y"];
    private static readonly string[] ExpressionMaskFields = ["Mask", "MaskR", "MaskG", "MaskB", "MaskA"];

    private static Kind GetStructKind(StructProperty prop)
    {
        if (prop.IsImmutable)
        {
            return prop.StructType switch
            {
                "Guid" when HasFields<IntProperty>(prop, GuidFields) => Kind.Guid,
                "LinearColor" when HasFields<FloatProperty>(prop, LinearColorFields) => Kind.LinearColor,
                "Color" when HasFields<ByteProperty>(prop, ColorFields) => Kind.Color,
                "Vector" when HasFields<FloatProperty>(prop, VectorFields) => Kind.Vector,
                "Vector2D" when HasFields<FloatProperty>(prop, Vector2DFields) => Kind.Vector2D,
                _ => Kind.Struct
            };
        }
        if (prop.StructType == "ExpressionInput" && TryGetExpressionInputFields(prop, out byte fields))
            return fields == 1 ? Kind.ExpressionReference : Kind.ExpressionMask;
        return Kind.Struct;
    }

    private static bool TryGetExpressionInputFields(StructProperty prop, out byte fields)
    {
        // The common input layouts contain an object reference and a sparse set of unit mask fields.
        // Tag these layouts only when their original order and values can be reconstructed.
        fields = 0;
        int previous = -1;
        foreach (Property field in prop.Properties)
        {
            if (field.Name.Number != 0 || field.StaticArrayIndex != 0) return false;
            int index = field switch
            {
                ObjectProperty { InternalPropType: PropertyType.ObjectProperty } when field.Name.Name == "Expression" => 0,
                IntProperty { Value: 1 } when Array.IndexOf(ExpressionMaskFields, field.Name.Name) is int maskIndex && maskIndex >= 0 => maskIndex + 1,
                _ => -1
            };
            if (index <= previous) return false;
            previous = index;
            fields |= (byte)(1 << index);
        }
        return true;
    }

    private static StructProperty ReadExpressionInput(PropertyReader reader, byte fields)
    {
        var properties = new PropertyCollection();
        if ((fields & 1) != 0)
            properties.Add(new ObjectProperty(ReadReference(reader), "Expression"));
        for (int i = 0; i < ExpressionMaskFields.Length; i++)
        {
            if ((fields & (2 << i)) != 0)
                properties.Add(new IntProperty(1, ExpressionMaskFields[i]));
        }
        return new StructProperty("ExpressionInput", properties);
    }

    private static bool HasFields<T>(StructProperty prop, string[] fields) where T : Property
    {
        if (prop.Properties.Count != fields.Length) return false;
        for (int i = 0; i < fields.Length; i++)
        {
            if (prop.Properties[i] is not T field || field.StaticArrayIndex != 0 || field.Name.Number != 0 ||
                !string.Equals(field.Name.Name, fields[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static void WriteValue(PropertyWriter writer, Property property, Kind kind)
    {
        switch (property)
        {
            case NoneProperty or BoolProperty:
                break;
            case IntProperty integer:
                WriteSigned(writer.For(Field.PropertyInt), integer.Value);
                break;
            case FloatProperty number:
                writer.For(Field.PropertyFloat).Write(number.Value);
                break;
            case ObjectProperty reference:
                WriteReference(writer, reference.Value);
                break;
            case NameProperty name:
                WriteNameReference(writer, name.Value);
                break;
            case ByteProperty byteValue:
                writer.For(Field.PropertyByte).Write(byteValue.Value);
                break;
            case BioMask4Property mask:
                writer.For(Field.PropertyByte).Write(mask.Value);
                break;
            case EnumProperty enumeration:
                WriteNameReference(writer, enumeration.EnumType);
                WriteNameReference(writer, enumeration.Value);
                break;
            case StrProperty text:
                writer.For(Field.PropertyString).Write(text.Value);
                break;
            case StringRefProperty stringRef:
                WriteSigned(writer.For(Field.PropertyInt), stringRef.Value);
                break;
            case DelegateProperty callback:
                WriteReference(writer, callback.Value.ContainingObjectUIndex);
                WriteNameReference(writer, callback.Value.FunctionName);
                break;
            case StructProperty structure when kind is Kind.ExpressionReference or Kind.ExpressionMask:
                TryGetExpressionInputFields(structure, out byte fields);
                if (kind == Kind.ExpressionMask) writer.For(Field.PropertyMask).Write(fields);
                if ((fields & 1) != 0)
                    WriteReference(writer, ((ObjectProperty)structure.Properties[0]).Value);
                break;
            case StructProperty structure when kind == Kind.Struct:
                WriteName(writer, Field.PropertyType, structure.StructType);
                WriteCollection(writer, structure.Properties);
                break;
            case StructProperty structure:
                BinaryWriter fixedFields = writer.For(kind switch
                {
                    Kind.Guid => Field.PropertyGuid,
                    Kind.Color => Field.PropertyColor,
                    _ => Field.PropertyFloat
                });
                foreach (Property field in structure.Properties)
                {
                    switch (field)
                    {
                        case IntProperty integer: fixedFields.Write(integer.Value); break;
                        case FloatProperty number: fixedFields.Write(number.Value); break;
                        case ByteProperty byteValue: fixedFields.Write(byteValue.Value); break;
                    }
                }
                break;
            case ImmutableByteArrayProperty bytes:
                WriteName(writer, Field.PropertyType, bytes.Reference);
                writer.For(Field.PropertyCount).Write7BitEncodedInt(bytes.Bytes.Length);
                writer.For(Field.PropertyBlob).Write(bytes.Bytes);
                break;
            case ArrayPropertyBase array:
                WriteName(writer, Field.PropertyType, array.Reference);
                writer.For(Field.PropertyCount).Write7BitEncodedInt(array.Count);
                foreach (Property item in array.Properties)
                {
                    Kind itemKind = GetKind(item);
                    if (kind is Kind.StructArray or Kind.BoolArray) writer.For(Field.PropertyKind).Write((byte)itemKind);
                    WriteValue(writer, item, itemKind);
                }
                break;
        }
    }

    private static Property ReadValue(PropertyReader reader, Kind kind) => kind switch
    {
        Kind.None => new NoneProperty(),
        Kind.False or Kind.True => new BoolProperty(kind == Kind.True),
        Kind.Int => new IntProperty(ReadSigned(reader.For(Field.PropertyInt))),
        Kind.Float => new FloatProperty(reader.For(Field.PropertyFloat).ReadSingle()),
        Kind.Object => new ObjectProperty(ReadReference(reader)),
        Kind.Interface => new ObjectProperty(ReadReference(reader)) { InternalPropType = PropertyType.InterfaceProperty },
        Kind.Component => new ObjectProperty(ReadReference(reader)) { InternalPropType = PropertyType.ComponentProperty },
        Kind.Name => new NameProperty(ReadNameReference(reader)),
        Kind.Byte => new ByteProperty(reader.For(Field.PropertyByte).ReadByte()),
        Kind.BioMask => new BioMask4Property(reader.For(Field.PropertyByte).ReadByte()),
        Kind.Enum => ReadEnum(reader),
        Kind.String => new StrProperty(reader.For(Field.PropertyString).ReadString()),
        Kind.StringRef => new StringRefProperty(ReadSigned(reader.For(Field.PropertyInt))),
        Kind.Delegate => new DelegateProperty(new ScriptDelegate(ReadReference(reader), ReadNameReference(reader))),
        Kind.Struct => ReadStruct(reader),
        Kind.ExpressionReference => ReadExpressionInput(reader, 1),
        Kind.ExpressionMask => ReadExpressionInput(reader, reader.For(Field.PropertyMask).ReadByte()),
        Kind.Guid => ReadFixedStruct(reader.For(Field.PropertyGuid), "Guid", GuidFields, (r, n) => new IntProperty(r.ReadInt32(), n)),
        Kind.LinearColor => ReadFixedStruct(reader.For(Field.PropertyFloat), "LinearColor", LinearColorFields, (r, n) => new FloatProperty(r.ReadSingle(), n)),
        Kind.Color => ReadFixedStruct(reader.For(Field.PropertyColor), "Color", ColorFields, (r, n) => new ByteProperty(r.ReadByte(), n)),
        Kind.Vector => ReadFixedStruct(reader.For(Field.PropertyFloat), "Vector", VectorFields, (r, n) => new FloatProperty(r.ReadSingle(), n)),
        Kind.Vector2D => ReadFixedStruct(reader.For(Field.PropertyFloat), "Vector2D", Vector2DFields, (r, n) => new FloatProperty(r.ReadSingle(), n)),
        Kind.ByteBlob => ReadByteBlob(reader),
        Kind.ObjectArray => ReadArray<ObjectProperty>(reader, Kind.Object),
        Kind.NameArray => ReadArray<NameProperty>(reader, Kind.Name),
        Kind.EnumArray => ReadArray<EnumProperty>(reader, Kind.Enum),
        Kind.StructArray => ReadArray<StructProperty>(reader, null),
        Kind.BoolArray => ReadArray<BoolProperty>(reader, null),
        Kind.StringArray => ReadArray<StrProperty>(reader, Kind.String),
        Kind.FloatArray => ReadArray<FloatProperty>(reader, Kind.Float),
        Kind.ByteArray => ReadArray<ByteProperty>(reader, Kind.Byte),
        Kind.StringRefArray => ReadArray<StringRefProperty>(reader, Kind.StringRef),
        Kind.IntArray => ReadArray<IntProperty>(reader, Kind.Int),
        _ => throw new InvalidDataException($"Invalid graph property type {kind}.")
    };

    private static EnumProperty ReadEnum(PropertyReader reader)
    {
        NameReference type = ReadNameReference(reader);
        return new EnumProperty(ReadNameReference(reader), type, reader.Package.Game);
    }

    private static StructProperty ReadStruct(PropertyReader reader)
    {
        string type = ReadName(reader, Field.PropertyType);
        PropertyCollection fields = ReadCollection(reader);
        return new StructProperty(type, fields, isImmutable: fields.IsImmutable);
    }

    private static StructProperty ReadFixedStruct(BinaryReader reader, string type, string[] names,
        Func<BinaryReader, NameReference, Property> readField)
    {
        var fields = new PropertyCollection { Capacity = names.Length };
        foreach (string name in names) fields.Add(readField(reader, new NameReference(name)));
        return new StructProperty(type, fields, isImmutable: true);
    }

    private static ImmutableByteArrayProperty ReadByteBlob(PropertyReader reader)
    {
        string reference = ReadName(reader, Field.PropertyType);
        byte[] bytes = reader.For(Field.PropertyBlob).ReadBytes(reader.For(Field.PropertyCount).Read7BitEncodedInt());
        return new ImmutableByteArrayProperty(bytes, default) { Reference = reference };
    }

    private static ArrayProperty<T> ReadArray<T>(PropertyReader reader, Kind? fixedKind)
        where T : Property
    {
        string reference = ReadName(reader, Field.PropertyType);
        int count = reader.For(Field.PropertyCount).Read7BitEncodedInt();
        var items = new List<T>(count);
        for (int i = 0; i < count; i++)
            items.Add((T)ReadValue(reader, fixedKind ?? (Kind)reader.For(Field.PropertyKind).ReadByte()));
        return new ArrayProperty<T>(items, default) { Reference = reference };
    }

    private static void WriteNameReference(PropertyWriter writer, NameReference name)
    {
        // The low bit indicates whether an instance number follows.
        int index = GetNameIndex(writer.Package, name.Name);
        int code = (index << 1) | (name.Number != 0 ? 1 : 0);
        writer.For(Field.PropertyNameValue).Write7BitEncodedInt(code);
        if (index == 1) writer.For(Field.PropertyInlineName).Write(name.Name);
        if (name.Number != 0) writer.For(Field.PropertyNameValueNumber).Write7BitEncodedInt(name.Number);
    }

    private static NameReference ReadNameReference(PropertyReader reader)
    {
        int code = reader.For(Field.PropertyNameValue).Read7BitEncodedInt();
        string name = ResolveName(reader, code >> 1);
        return new NameReference(name, (code & 1) != 0 ? reader.For(Field.PropertyNameValueNumber).Read7BitEncodedInt() : 0);
    }

    private static void WriteName(PropertyWriter writer, Field field, string name)
    {
        int index = GetNameIndex(writer.Package, name);
        writer.For(field).Write7BitEncodedInt(index);
        if (index == 1) writer.For(Field.PropertyInlineName).Write(name);
    }

    private static string ReadName(PropertyReader reader, Field field) =>
        ResolveName(reader, reader.For(field).Read7BitEncodedInt());

    private static int GetNameIndex(IMEPackage package, string name)
    {
        if (name == null) return 0;
        int index = package.findName(name);
        // Immutable struct member names and array references may be implicit in the native package.
        return index >= 0 && string.Equals(package.GetNameEntry(index), name, StringComparison.Ordinal) ? index + 2 : 1;
    }

    private static string ResolveName(PropertyReader reader, int index) => index switch
    {
        0 => null,
        1 => reader.For(Field.PropertyInlineName).ReadString(),
        _ => reader.Package.GetNameEntry(index - 2)
    };

    private static void WriteSigned(BinaryWriter writer, int value) =>
        writer.Write7BitEncodedInt(unchecked((value << 1) ^ (value >> 31)));

    private static int ReadSigned(BinaryReader reader)
    {
        uint value = (uint)reader.Read7BitEncodedInt();
        return (int)(value >> 1) ^ -((int)value & 1);
    }

    private static void WriteReference(PropertyWriter writer, int uIndex)
    {
        // Zero is null. Odd codes are imports. Even nonzero codes are export-relative deltas.
        long value = uIndex;
        long delta = value - writer.OwningExportIndex;
        long code = value switch
        {
            0 => 0,
            < 0 => -value * 2 - 1,
            _ => (((delta << 1) ^ (delta >> 63)) + 1) * 2
        };
        writer.For(Field.PropertyReference).Write7BitEncodedInt64(code);
    }

    private static int ReadReference(PropertyReader reader)
    {
        long code = reader.For(Field.PropertyReference).Read7BitEncodedInt64();
        if (code == 0) return 0;
        if ((code & 1) != 0) return (int)(-(code >> 1) - 1);
        long deltaCode = (code >> 1) - 1;
        return (int)(reader.OwningExportIndex + ((deltaCode >> 1) ^ -(deltaCode & 1)));
    }
}
