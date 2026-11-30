using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.DebugTools;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Gammtek.Extensions.Collections.Generic;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Collections;

namespace LegendaryExplorerCore.Unreal.ObjectInfo
{
    public static class GlobalUnrealObjectInfo
    {
        // LEX: Don't change ME3ExplorerTrashPackage, CustomNativeAdditions names. No real point as it will cause some internal issues if package is opened on older toolset
        public const string Me3ExplorerCustomNativeAdditionsName = "ME3Explorer_CustomNativeAdditions";

        public static List<ClassInfo> GetNonAbstractDerivedClassesOf(string baseClassName, MEGame game) =>
            GetClasses(game).Values.Where(info => info.ClassName != baseClassName && !info.isAbstract && IsA(info.ClassName, baseClassName, game)).ToList();

        public static bool IsImmutable(string structType, MEGame game) =>
            game switch
            {
                MEGame.ME1 => ME1UnrealObjectInfo.IsImmutableStruct(structType),
                MEGame.ME2 => ME2UnrealObjectInfo.IsImmutableStruct(structType),
                MEGame.ME3 => ME3UnrealObjectInfo.IsImmutableStruct(structType),
                MEGame.LE1 => LE1UnrealObjectInfo.IsImmutableStruct(structType),
                MEGame.LE2 => LE2UnrealObjectInfo.IsImmutableStruct(structType),
                MEGame.LE3 => LE3UnrealObjectInfo.IsImmutableStruct(structType),
                MEGame.LMP => LMPUnrealObjectInfo.IsImmutableStruct(structType),
                MEGame.UDK => UDKUnrealObjectInfo.IsImmutableStruct(structType),
                _ => false,
            };

        // do not remove as other projects outside of LEX use this method
        /// <summary>
        /// Tests if this entry inherits from another class. This should only be used on objects that have a class of 'Class'.
        /// </summary>
        /// <param name="entry"></param>
        /// <param name="baseClass"></param>
        /// <param name="customClassInfos"></param>
        /// <returns></returns>
        public static bool InheritsFrom(this IEntry entry, string baseClass,
            Dictionary<string, ClassInfo> customClassInfos = null)
        {
#if DEBUG

            if (entry.ClassName != @"Class")
            {
                Debug.WriteLine(
                    @"InheritsFrom() is being used on a non-class object. This is likely bad design - Use IsA() for non-class objects.");
                Console.WriteLine(
                    @"InheritsFrom() is being used on a non-class object. This is likely bad design - Use IsA() for non-class objects.");
            }
#endif
            return IsA(entry.ObjectName.Name, baseClass, entry.FileRef.Game, customClassInfos, (entry as ExportEntry)?.SuperClassName);
        }
        public static bool IsA(this ClassInfo info, string baseClass, MEGame game, Dictionary<string, ClassInfo> customClassInfos = null) => IsA(info.ClassName, baseClass, game, customClassInfos);
        public static bool IsA(this IEntry entry, string baseClass, Dictionary<string, ClassInfo> customClassInfos = null) => IsA(entry.ClassName, baseClass, entry.Game, customClassInfos, ((entry as ExportEntry)?.Class as ExportEntry)?.SuperClassName);
        /// <summary>
        /// Base classes for types that can't go in the class database. See the note on Class in <see cref="AddIntrinsicClasses"/>.
        /// </summary>
        private static readonly Dictionary<string, string> IntrinsicBaseClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Class"] = "State"
        };

        public static bool IsA(string className, string baseClass, MEGame game, Dictionary<string, ClassInfo> customClassInfos = null, string knownSuperClass = null)
        {
            if (className == baseClass) return true;
            if (baseClass == @"Object") return true; //Everything inherits from Object
            if (knownSuperClass != null && baseClass == knownSuperClass) return true; // We already know it's a direct descendant
            var classes = GetClasses(game) ?? throw new ArgumentOutOfRangeException(nameof(game), game, null);
            while (true)
            {
                if (className == baseClass)
                {
                    return true;
                }

                if (customClassInfos != null && customClassInfos.TryGetValue(className, out ClassInfo info))
                {
                    className = info.baseClass;
                }
                else if (classes.TryGetValue(className, out info))
                {
                    className = info.baseClass;
                }
                else if (IntrinsicBaseClasses.TryGetValue(className, out string intrinsicBase))
                {
                    className = intrinsicBase;
                }
                else if (knownSuperClass != null && classes.TryGetValue(knownSuperClass, out info))
                {
                    // We don't have this class in DB but we have super class (e.g. this is custom class without custom class info generated).
                    // We will just ignore this class and jump to our known super class
                    className = info.baseClass;
                    knownSuperClass = null; // Don't use it again
                }
                else
                {
                    break;
                }
                //if baseClass were Object, this method would have already returned.
                //That we're here means we're at the root of the hierarchy, no need to TryGet Object's ClassInfo
                if (className == "Object")
                {
                    break;
                }
            }
            return false;
        }

        public static bool IsA(this IEntry entry, ISet<string> baseClasses)
        {
            if (entry is null) return false;

            if (baseClasses.Contains("Object")) return true;

            string className = entry.ClassName;
            var classes = GetClasses(entry.Game);
            while (className != "Object")
            {
                if (baseClasses.Contains(className)) return true;

                if (classes.TryGetValue(className, out ClassInfo info))
                {
                    className = info.baseClass;
                }
                else
                {
                    break;
                }
            }
            return false;
        }

        /// <summary>
        /// Checks if the full path name of this entry is known to be defined in native only
        /// </summary>
        /// <param name="entry"></param>
        /// <returns></returns>
        public static bool IsAKnownNativeClass(this IEntry entry) => IsAKnownNativeClass(entry.InstancedFullPath, entry.Game);

        /// <summary>
        /// Checks if the full path name is known to be defined in native only
        /// </summary>
        /// <param name="entry"></param>
        /// <returns></returns>
        public static bool IsAKnownNativeClass(string fullPathName, MEGame game)
        {
            if (IsAKnownNativeClassGlobally(fullPathName)) return true;
            switch (game)
            {
                case MEGame.ME1: return ME1UnrealObjectInfo.IsAKnownGameSpecificNativeClass(fullPathName);
                case MEGame.ME2: return ME2UnrealObjectInfo.IsAKnownGameSpecificNativeClass(fullPathName);
                case MEGame.ME3: return ME3UnrealObjectInfo.IsAKnownGameSpecificNativeClass(fullPathName);
                case MEGame.UDK: return UDKUnrealObjectInfo.IsAKnownGameSpecificNativeClass(fullPathName);
                case MEGame.LE1: return LE1UnrealObjectInfo.IsAKnownGameSpecificNativeClass(fullPathName);
                case MEGame.LE2: return LE2UnrealObjectInfo.IsAKnownGameSpecificNativeClass(fullPathName);
                case MEGame.LE3: return LE3UnrealObjectInfo.IsAKnownGameSpecificNativeClass(fullPathName);
                case MEGame.LMP: return LMPUnrealObjectInfo.IsAKnownGameSpecificNativeClass(fullPathName);
                default: return false;
            }
            ;
        }

        /// <summary>
        /// List of all known classes that are only defined in native code.
        /// These are not able to be handled for things like InheritsFrom as they are not in the property info database.
        /// </summary>
        public static readonly string[] KnownGlobalNativeClasses =
        {
            // We should verify these don't exist by fetching the path
            // of the objects out of an ObjectDB. If the result is null
            // then no object of that name exists.

            @"Engine.CodecMovieBink",
            @"Engine.Level",
            @"Engine.LightMapTexture2D",
            @"Engine.Model",
            @"Engine.Polys",
            @"Engine.ShadowMap1D",
            @"Engine.StaticMesh",
            @"Engine.World",
            @"Engine.ShaderCache",
            @"Core.ObjectProperty",
            @"Core.Function",
            @"Core.ClassProperty",
            @"Core.IntProperty",
            @"Core.Class",
            @"Core.BoolProperty",
            @"Core.FloatProperty",
            @"Core.ArrayProperty",
            @"Core.DelegateProperty",
            @"Core.StructProperty",
            @"Core.ScriptStruct",
            @"Core.StringRefProperty",
            @"Core.StrProperty",
            @"Core.NameProperty",
            @"Core.ByteProperty",
            @"Core.Enum",
            @"Core.Const",
            @"Core.ComponentProperty",
            @"Core.InterfaceProperty",
            @"Core.MapProperty",
            @"Core.Property",
            @"Core.State",
        };

        /// <summary>
        /// If this is a known native class that exists natively only across all supported games
        /// </summary>
        /// <param name="fullPathName">The path to check</param>
        /// <returns>True if in the list, false otherwise</returns>
        public static bool IsAKnownNativeClassGlobally(string fullPathName)
        {
            return KnownGlobalNativeClasses.Contains(fullPathName, StringComparer.CurrentCultureIgnoreCase);
        }

        public static SequenceObjectInfo GetSequenceObjectInfo(MEGame game, string className)
        {
            return GetSequenceObjects(game).TryGetValue(className, out SequenceObjectInfo seqInfo) ? seqInfo : null;
        }

        public static string GetEnumType(MEGame game, NameReference propName, string typeName, ClassInfo nonVanillaClassInfo = null) =>
            GetPropertyInfo(game, propName, typeName, nonVanillaClassInfo)?.Reference;

        public static List<NameReference> GetEnumValues(MEGame game, string enumName, bool includeNone = false)
        {
            var enums = GetEnums(game);
            if (enums.TryGetValue(enumName, out List<NameReference> values))
            {
                values = new List<NameReference>(values);
                if (includeNone)
                {
                    values.Insert(0, "None");
                }
                return values;
            }
            return null;
        }

        public static bool IsValidEnum(MEGame game, string enumName) => GetEnums(game)?.ContainsKey(enumName) ?? false;

        /// <summary>
        /// Recursively gets class defaults, traveling up inheritance chain, but stopping at <paramref name="notIncludingClass"></paramref>
        /// </summary>
        /// <param name="game"></param>
        /// <param name="className"></param>
        /// <param name="notIncludingClass"></param>
        /// <returns></returns>
        public static PropertyCollection getClassDefaults(MEGame game, string className, string notIncludingClass = null)
        {
            Dictionary<string, ClassInfo> classes = GetClasses(game);
            if (classes.TryGetValue(className, out ClassInfo info))
            {
                try
                {
                    // (none without the game's path, which is where the packages declaring classes are)
                    if (MEDirectories.GetBioGamePath(game) == null) return null;
                    PropertyCollection props = new();
                    while (info != null && info.ClassName != notIncludingClass)
                    {
                        using IMEPackage importPcc = OpenClassPackage(game, info);
                        if (importPcc != null)
                        {
                            ExportEntry classExport = importPcc.GetUExport(info.exportIndex);
                            var classBin = ObjectBinary.From<UClass>(classExport);
                            ExportEntry defaults = importPcc.GetUExport(classBin.Defaults);

                            foreach (var prop in defaults.GetProperties())
                            {
                                if (!props.ContainsNamedProp(prop.Name, prop.StaticArrayIndex))
                                {
                                    props.Add(prop);
                                }
                            }
                        }

                        classes.TryGetValue(info.baseClass, out info);
                    }
                    return props;
                }
                catch
                {
                    return null;
                }
            }
            return null;
        }

        /// <summary>What the engine's editor edits on a class, read from the packages declaring it and its base classes: see <see cref="GetEditableClassInfo"/></summary>
        /// <param name="Properties">
        /// Those the editor shows (declared var(), so <see cref="UnrealFlags.EPropertyFlags.Editable"/>), with the category each is declared in: the base
        /// classes' first, each class's in the order its compiler linked them, which groups them by type
        /// </param>
        /// <param name="Defaults">The class's defaults, a class's own over its base classes', with their references into the declaring packages' tables</param>
        /// <param name="DefaultReferences">The objects the defaults reference, by property: each one's instanced full path and class, or null for None</param>
        /// <param name="StructFields">The editable fields of the struct types of the editable properties, by struct type, as <paramref name="Properties"/></param>
        public sealed record EditableClassInfo(
            IReadOnlyList<(NameReference Name, string Category)> Properties,
            PropertyCollection Defaults,
            IReadOnlyDictionary<NameReference, (string Path, string ClassName)?> DefaultReferences,
            IReadOnlyDictionary<string, IReadOnlyList<(NameReference Name, string Category)>> StructFields);

        /// <summary>
        /// Reads what the engine's editor edits on <paramref name="className"/> and its base classes, stopping at <paramref name="notIncludingClass"/>,
        /// opening each package declaring them once for this read. Null when a class or struct isn't in the game's database, or its package isn't found
        /// </summary>
        public static EditableClassInfo GetEditableClassInfo(MEGame game, string className, string notIncludingClass = null)
        {
            using var packages = new ClassPackages(game);
            var defaults = new PropertyCollection();
            var references = new Dictionary<NameReference, (string Path, string ClassName)?>();
            var properties = EditableProperties(packages, GetClasses(game), className, notIncludingClass, (package, classExport) =>
            {
                foreach (var property in package.GetUExport(ObjectBinary.From<UClass>(classExport).Defaults).GetProperties())
                {
                    if (!defaults.ContainsNamedProp(property.Name, property.StaticArrayIndex)) defaults.Add(property);
                    if (property is ObjectProperty reference)
                        references.TryAdd(reference.Name, reference.ResolveToEntry(package) is { } entry ? (entry.InstancedFullPath, entry.ClassName) : null);
                }
            });
            if (properties == null) return null;
            var fields = new Dictionary<string, IReadOnlyList<(NameReference, string)>>();
            foreach (string structType in properties.Select(p => p.StructType).OfType<string>().Distinct())
            {
                if (EditableProperties(packages, GetStructs(game), structType, null, null) is not { } structFields) return null;
                fields.Add(structType, [..structFields.Select(f => (f.Name, f.Category))]);
            }
            return new([..properties.Select(p => (p.Name, p.Category))], defaults, references, fields);
        }

        //the editable properties declared by a class or struct and its bases, the bases' first, with each struct property's struct type; each class's
        //export is also given to readClass. Null when one isn't in the table or its package isn't found
        private static List<(NameReference Name, string Category, string StructType)> EditableProperties(ClassPackages packages,
            Dictionary<string, ClassInfo> table, string name, string notIncludingClass, Action<IMEPackage, ExportEntry> readClass)
        {
            var chain = new List<List<(NameReference, string, string)>>();
            // (the database gives a root class or struct the base class Class)
            for (; name != notIncludingClass && name != "Class"; name = table[name].baseClass)
            {
                if (name == null || !table.TryGetValue(name, out ClassInfo info) || packages.For(info) is not { } package) return null;
                ExportEntry export = package.GetUExport(info.exportIndex);
                readClass?.Invoke(package, export);
                var declared = new List<(NameReference, string, string)>();
                var visited = new HashSet<int>();
                for (int child = ((UStruct)ObjectBinary.From(export)).Children; child > 0 && visited.Add(child);)
                {
                    if (ObjectBinary.From(package.GetUExport(child)) is not UField field) break;
                    if (field is UProperty property && property.PropertyFlags.Has(UnrealFlags.EPropertyFlags.Editable))
                        declared.Add((property.Export.ObjectName, property.Category.Instanced,
                            property is UStructProperty structProperty ? package.GetEntry(structProperty.Struct)?.ObjectName.Instanced : null));
                    child = field.Next;
                }
                chain.Add(declared);
            }
            return chain.AsEnumerable().Reverse().SelectMany(declared => declared).ToList();
        }

        //the packages declaring the classes of one walk up a class chain, each opened once
        private sealed class ClassPackages(MEGame game) : IDisposable
        {
            private readonly Dictionary<string, IMEPackage> opened = new(StringComparer.OrdinalIgnoreCase);

            //null when it isn't found
            public IMEPackage For(ClassInfo info)
            {
                if (!opened.TryGetValue(info.pccPath, out IMEPackage package))
                    opened.Add(info.pccPath, package = OpenClassPackage(game, info));
                return package;
            }

            public void Dispose()
            {
                foreach (IMEPackage package in opened.Values) package?.Dispose();
            }
        }

        //null when it isn't found
        private static IMEPackage OpenClassPackage(MEGame game, ClassInfo info)
        {
            Stream loadStream = null;
            // (no path while the game isn't installed or configured)
            string filepathTL = MEDirectories.GetBioGamePath(game) is { } bioGame ? Path.Combine(bioGame, info.pccPath) : null;
            if (File.Exists(info.pccPath))
            {
                loadStream = MEPackageHandler.ReadAllFileBytesIntoMemoryStream(info.pccPath);
            }
            else if (info.pccPath == Me3ExplorerCustomNativeAdditionsName)
            {
                loadStream = LegendaryExplorerCoreUtilities.GetCustomAppResourceStream(game);
            }
            else if (File.Exists(filepathTL))
            {
                loadStream = MEPackageHandler.ReadAllFileBytesIntoMemoryStream(filepathTL);
            }

            if (game == MEGame.ME1 && !File.Exists(filepathTL) && ME1Directory.DefaultGamePath != null)
            {
                filepathTL = Path.Combine(ME1Directory.DefaultGamePath, info.pccPath); //for files from ME1 DLC
                if (File.Exists(filepathTL))
                {
                    loadStream = MEPackageHandler.ReadAllFileBytesIntoMemoryStream(filepathTL);
                }
            }
            return loadStream == null ? null : MEPackageHandler.OpenMEPackageFromStream(loadStream);
        }

        /// <summary>
        /// Gets the type of an array
        /// </summary>
        /// <param name="game">What game we are looking info for</param>
        /// <param name="propName">Name of the array property</param>
        /// <param name="className">Name of the class that should contain the information. If contained in a struct, this will be the name of the struct type</param>
        /// <param name="parsingEntry">Entry that is being parsed. Used for dynamic lookup if it's not in the DB</param>
        /// <param name="packageCache"></param>
        /// <returns></returns>
        public static ArrayType GetArrayType(MEGame game, NameReference propName, string className, IEntry parsingEntry = null, PackageCache packageCache = null)
        {
            var export = parsingEntry as ExportEntry;
            PropertyInfo p = GetPropertyInfo(game, propName, className, containingExport: export, packageCache: packageCache);
            if (p is null && export is not null)
            {
                if (!export.IsClass && export.Class is ExportEntry classExport)
                {
                    export = classExport;
                }
                if (export.IsClass)
                {
                    ClassInfo currentInfo = generateClassInfo(export, packageCache: packageCache);
                    if (currentInfo != null) // If during relink we find invalid data - this could occur
                    {
                        if (currentInfo.ClassName != export.ObjectName.Instanced)
                        {
                            // generateClassInfo will return parent info if it was also not in DB
                            // We must re-fetch data now that it was added
                            currentInfo = generateClassInfo(export, packageCache: packageCache);
                        }

                        p = GetPropertyInfo(game, propName, className, currentInfo, export, packageCache);
                    }
                }
                else if (export.ClassName == "ScriptStruct")
                {
                    ClassInfo currentInfo = generateClassInfo(export, packageCache: packageCache, isStruct: true);
                    if (currentInfo != null) // If during relink we find invalid data - this could occur
                    {
                        if (currentInfo.ClassName != export.ObjectName.Instanced)
                        {
                            // generateClassInfo will return parent info if it was also not in DB
                            // We must re-fetch data now that it was added
                            currentInfo = generateClassInfo(export, packageCache: packageCache, isStruct: true);
                        }

                        p = GetPropertyInfo(game, propName, className, currentInfo, export, packageCache);
                    }
                }
            }
            if (p is null)
            {
                Debug.WriteLine($"[{game}] Array type lookup failed for {propName.Instanced} in class {className} in export {parsingEntry?.FileRef.GetEntryString(parsingEntry.UIndex)} in {parsingEntry?.FileRef.FilePath}");
            }
            return GetArrayType(game, p);
        }

        internal static ArrayType GetArrayType(MEGame game, PropertyInfo p)
        {
            if (p is not null)
            {
                switch (p.Reference)
                {
                    case "NameProperty":
                        return ArrayType.Name;
                    case "BoolProperty":
                        return ArrayType.Bool;
                    case "ByteProperty":
                        return ArrayType.Byte;
                    case "StrProperty":
                        return ArrayType.String;
                    case "FloatProperty":
                        return ArrayType.Float;
                    case "IntProperty":
                        return ArrayType.Int;
                    case "StringRefProperty":
                        return ArrayType.StringRef;
                }

                if (GetEnums(game).ContainsKey(p.Reference))
                {
                    return ArrayType.Enum;
                }

                if (GetStructs(game).ContainsKey(p.Reference))
                {
                    return ArrayType.Struct;
                }

                return ArrayType.Object;
            }
            Debug.WriteLine("Array type lookup failed due to no info provided, defaulting to int");
            return LegendaryExplorerCoreLibSettings.Instance.ParseUnknownArrayTypesAsObject ? ArrayType.Object : ArrayType.Int;
        }

        /// <summary>
        /// Gets property information for a property by name & containing class or struct name
        /// </summary>
        /// <param name="game">Game to lookup informatino from</param>
        /// <param name="propname">Name of property information to look up</param>
        /// <param name="containingClassOrStructName">Name of containing class or struct name</param>
        /// <param name="nonVanillaClassInfo">Dynamically built property info</param>
        /// <returns></returns>
        public static PropertyInfo GetPropertyInfo(MEGame game, NameReference propname, string containingClassOrStructName, ClassInfo nonVanillaClassInfo = null, ExportEntry containingExport = null, PackageCache packageCache = null)
        {
            bool inStruct = false;
            PropertyInfo p = null;
            switch (game)
            {
                case MEGame.ME1 when containingExport == null || containingExport.FileRef.Platform != MEPackage.GamePlatform.PS3:
                    p = ME1UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct, nonVanillaClassInfo, containingExport: containingExport);
                    break;
                case MEGame.ME2 when containingExport == null || containingExport.FileRef.Platform != MEPackage.GamePlatform.PS3:
                    p = ME2UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct, nonVanillaClassInfo, containingExport: containingExport);
                    break;
                case MEGame.ME1 when containingExport.FileRef.Platform == MEPackage.GamePlatform.PS3:
                case MEGame.ME2 when containingExport.FileRef.Platform == MEPackage.GamePlatform.PS3:
                case MEGame.ME3:
                    p = ME3UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct, nonVanillaClassInfo, containingExport: containingExport);
                    break;
                case MEGame.UDK:
                    p = UDKUnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct, nonVanillaClassInfo, containingExport: containingExport);
                    break;
                case MEGame.LE1:
                    p = LE1UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct, nonVanillaClassInfo, containingExport: containingExport);
                    break;
                case MEGame.LE2:
                    p = LE2UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct, nonVanillaClassInfo, containingExport: containingExport);
                    break;
                case MEGame.LE3:
                    p = LE3UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct, nonVanillaClassInfo, containingExport: containingExport);
                    break;
                case MEGame.LMP:
                    p = LMPUnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct, nonVanillaClassInfo, containingExport: containingExport);
                    break;
            }
            if (p == null)
            {
                inStruct = true;
                switch (game)
                {
                    case MEGame.ME1 when containingExport == null || containingExport.FileRef.Platform != MEPackage.GamePlatform.PS3:
                        p = ME1UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct);
                        break;
                    case MEGame.ME2 when containingExport == null || containingExport.FileRef.Platform != MEPackage.GamePlatform.PS3:
                        p = ME2UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct);
                        break;
                    case MEGame.ME1 when containingExport.FileRef.Platform == MEPackage.GamePlatform.PS3:
                    case MEGame.ME2 when containingExport.FileRef.Platform == MEPackage.GamePlatform.PS3:
                    case MEGame.ME3:
                        p = ME3UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct);
                        break;
                    case MEGame.UDK:
                        p = UDKUnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct);
                        break;
                    case MEGame.LE1:
                        p = LE1UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct);
                        break;
                    case MEGame.LE2:
                        p = LE2UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct);
                        break;
                    case MEGame.LE3:
                        p = LE3UnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct);
                        break;
                    case MEGame.LMP:
                        p = LMPUnrealObjectInfo.getPropertyInfo(containingClassOrStructName, propname, inStruct);
                        break;
                }
            }
            return p;
        }

        /// <summary>
        /// Gets the default values for a struct
        /// </summary>
        /// <param name="game">Game to pull info from</param>
        /// <param name="structName">Struct type name</param>
        /// <param name="stripTransients">Strip transients from the struct</param>
        /// <param name="packageCache"></param>
        /// <param name="shouldReturnClone">Return a deep copy of the struct</param>
        /// <returns></returns>
        public static PropertyCollection getDefaultStructValue(MEGame game, string structName, bool stripTransients, IMEPackage package, PackageCache packageCache = null, bool shouldReturnClone = true)
        {
            var defaultStructValues = game switch
            {
                MEGame.ME1 => stripTransients ? ME1UnrealObjectInfo.defaultStructValuesME1 : DefaultStructValuesWithTransientsME1,
                MEGame.ME2 => stripTransients ? ME2UnrealObjectInfo.defaultStructValuesME2 : DefaultStructValuesWithTransientsME2,
                MEGame.ME3 => stripTransients ? ME3UnrealObjectInfo.defaultStructValuesME3 : DefaultStructValuesWithTransientsME3,
                MEGame.LE1 => stripTransients ? LE1UnrealObjectInfo.defaultStructValuesLE1 : DefaultStructValuesWithTransientsLE1,
                MEGame.LE2 => stripTransients ? LE2UnrealObjectInfo.defaultStructValuesLE2 : DefaultStructValuesWithTransientsLE2,
                MEGame.LE3 => stripTransients ? LE3UnrealObjectInfo.defaultStructValuesLE3 : DefaultStructValuesWithTransientsLE3,
                MEGame.LMP => stripTransients ? LMPUnrealObjectInfo.defaultStructValuesLMP : DefaultStructValuesWithTransientsLMP,
                MEGame.UDK => stripTransients ? UDKUnrealObjectInfo.defaultStructValuesUDK : DefaultStructValuesWithTransientsUDK,
                _ => throw new ArgumentOutOfRangeException(nameof(game), game, null)
            };
            if (defaultStructValues.TryGetValue(structName, out var cachedProps))
            {
                return shouldReturnClone ? cachedProps.DeepClone() : cachedProps;
            }
            var structs = GetStructs(game);
            bool isImmutable = IsImmutable(structName, game);
            if (structs.TryGetValue(structName, out ClassInfo info))
            {
                IMEPackage importPcc = null;

                try
                {
                    PropertyCollection props = [];
                    //apply from most to least derived, so that the most derived values override.
                    var structDefaults = new List<List<Property>>();
                    while (info is not null)
                    {
                        foreach ((NameReference propName, PropertyInfo propInfo) in info.properties)
                        {
                            if (stripTransients && propInfo.Transient)
                            {
                                continue;
                            }

                            if (GetDefaultProperty(game, propName, propInfo, packageCache, package, stripTransients,
                                    isImmutable) is Property prop)
                            {
                                props.Add(prop);
                                if (propInfo.IsStaticArray())
                                {
                                    for (int i = 1; i < propInfo.StaticArrayLength; i++)
                                    {
                                        prop = GetDefaultProperty(game, propName, propInfo, packageCache, package,
                                            stripTransients, isImmutable);
                                        prop.StaticArrayIndex = i;
                                        props.Add(prop);
                                    }
                                }
                            }
                        }

                        string filepath = null;
                        if (MEDirectories.GetBioGamePath(game) is string bioGamePath)
                        {
                            filepath = Path.Combine(bioGamePath, info.pccPath);
                        }

                        Stream loadStream = null;
                        if (packageCache != null)
                        {
                            packageCache.TryGetCachedPackage(filepath, true, out importPcc);
                            if (importPcc == null)
                                packageCache.TryGetCachedPackage(info.pccPath, true,
                                    out importPcc); // some cache types may have different behavior (such as relative package cache)

                            if (importPcc != null)
                            {
                                // Use this one
                                readDefaultProps(importPcc, structDefaults, packageCache: packageCache);
                            }
                        }
                        else if (filepath != null && MEPackageHandler.TryGetPackageFromCache(filepath, out importPcc))
                        {
                            readDefaultProps(importPcc, structDefaults, packageCache: packageCache);
                        }
                        else if (File.Exists(info.pccPath))
                        {
                            filepath = info.pccPath;
                            loadStream = MEPackageHandler.ReadAllFileBytesIntoMemoryStream(info.pccPath);
                        }
                        else if (info.pccPath == Me3ExplorerCustomNativeAdditionsName)
                        {
                            filepath = game switch
                            {
                                MEGame.ME1 => "GAMERESOURCES_ME1",
                                MEGame.ME2 => "GAMERESOURCES_ME2",
                                MEGame.ME3 => "GAMERESOURCES_ME3",
                                MEGame.LE1 => "GAMERESOURCES_LE1",
                                MEGame.LE2 => "GAMERESOURCES_LE2",
                                MEGame.LE3 => "GAMERESOURCES_LE3",
                                // Not supported for LMP
                                _ => throw new ArgumentOutOfRangeException(nameof(game), game, null)
                            };
                            loadStream = LegendaryExplorerCoreUtilities.LoadFileFromCompressedResource(
                                "GameResources.zip", LegendaryExplorerCoreLib.CustomResourceFileName(game));
                        }
                        else if (filepath != null && File.Exists(filepath))
                        {
                            loadStream = MEPackageHandler.ReadAllFileBytesIntoMemoryStream(filepath);
                        }

                        if (importPcc == null && loadStream != null)
                        {
                            // Seeing if this is faster...
                            // We would somehow need to know the dependencies of the object, which isn't something we can
                            // really do without loading it to begin wiht
                            //importPcc = MEPackageHandler.UnsafePartialLoadFromStream(loadStream, filepath,
                            //    x => x.ClassName.CaseInsensitiveEquals("ScriptStruct") ||
                            //         x.ClassName.EndsWith("Property", StringComparison.OrdinalIgnoreCase));

                            importPcc = MEPackageHandler.OpenMEPackageFromStream(loadStream, filepath,
                                useSharedPackageCache: true);
                            readDefaultProps(importPcc, structDefaults, packageCache);
                        }

                        structs.TryGetValue(info.baseClass, out info);
                    }

                    for (int i = structDefaults.Count - 1; i >= 0; i--)
                    {
                        foreach (var prop in structDefaults[i])
                        {
                            props.TryReplaceProp(prop);
                        }
                    }
                    props.Add(new NoneProperty());


                    // Do not cache anything with object properties; they will need relinked.
                    bool canCache = true;
                    var propsToReturn = props;
                    if (shouldReturnClone)
                    {
                        propsToReturn = props.DeepClone();

                        if (package != null)
                        {
                            // We should make sure object references are correct for the package the defaults are being returned to
                            // I don't think for this call the export being relinked matters. Normally it is passed through relinker,
                            // but we are not relinking an export, but it is used for filerefs.
                            Relinker.RelinkPropertyCollection(importPcc, package, propsToReturn, new RelinkerOptionsPackage() { PortExportsAsImportsWhenPossible = true }, out var hasObjectProperties);
                            if (hasObjectProperties)
                                canCache = false;
                        }
                    }
                    else
                    {
                        // This does not relink - it just tells us if it has object properties or not.
                        Relinker.RelinkPropertyCollection(importPcc, null, propsToReturn, new RelinkerOptionsPackage(), out var hasObjectProperties);
                        canCache = !hasObjectProperties;
                    }

                    if (canCache)
                    {
                        defaultStructValues.TryAdd(structName, props);
                    }

                    return propsToReturn;
                }
                catch (Exception e)
                {
                    LECLog.Warning($@"Exception getting default {game} struct property for {structName}: {e.Message}");
                    return null;
                }
                finally
                {
                    importPcc?.Dispose();
                }
            }
            return null;

            void readDefaultProps(IMEPackage impPackage, List<List<Property>> levels, PackageCache packageCache)
            {
                var exportToRead = impPackage.GetUExport(info.exportIndex);
                levels.Add(exportToRead.GetBinaryData<UScriptStruct>(packageCache).Defaults.Where(prop => prop is not NoneProperty).ToList());
            }
        }

        private static readonly ConcurrentDictionary<string, PropertyCollection> DefaultStructValuesWithTransientsME1 = new();
        private static readonly ConcurrentDictionary<string, PropertyCollection> DefaultStructValuesWithTransientsME2 = new();
        private static readonly ConcurrentDictionary<string, PropertyCollection> DefaultStructValuesWithTransientsME3 = new();
        private static readonly ConcurrentDictionary<string, PropertyCollection> DefaultStructValuesWithTransientsLE1 = new();
        private static readonly ConcurrentDictionary<string, PropertyCollection> DefaultStructValuesWithTransientsLE2 = new();
        private static readonly ConcurrentDictionary<string, PropertyCollection> DefaultStructValuesWithTransientsLE3 = new();
        private static readonly ConcurrentDictionary<string, PropertyCollection> DefaultStructValuesWithTransientsLMP = new();
        private static readonly ConcurrentDictionary<string, PropertyCollection> DefaultStructValuesWithTransientsUDK = new();

        public static UMultiMap<NameReference, PropertyInfo> GetAllProperties(MEGame game, string typeName)
        {
            var props = new UMultiMap<NameReference, PropertyInfo>();

            ClassInfo info = GetClassOrStructInfo(game, typeName);
            while (info != null)
            {
                props.AddRange(info.properties);
                info = GetClassOrStructInfo(game, info.baseClass);
            }

            return props;
        }

        public static ClassInfo GetClassOrStructInfo(MEGame game, string typeName)
        {
            if (typeName == @"Class")
                return null; // Has nothing we can use.

            ClassInfo result;
            _ = GetClasses(game).TryGetValue(typeName, out result) || GetStructs(game).TryGetValue(typeName, out result);
            if (result is null && game is MEGame.UDK)
            {
                _ = GetClasses(game).TryGetValue(typeName, out result) || GetStructs(game).TryGetValue(typeName, out result);
            }

            return result;
        }

        public static Dictionary<string, ClassInfo> GetClasses(MEGame game)
        {
            return game switch
            {
                MEGame.ME1 => ME1UnrealObjectInfo.ObjectInfo.Classes,
                MEGame.ME2 => ME2UnrealObjectInfo.ObjectInfo.Classes,
                MEGame.ME3 => ME3UnrealObjectInfo.ObjectInfo.Classes,
                MEGame.LE1 => LE1UnrealObjectInfo.ObjectInfo.Classes,
                MEGame.LE2 => LE2UnrealObjectInfo.ObjectInfo.Classes,
                MEGame.LE3 => LE3UnrealObjectInfo.ObjectInfo.Classes,
                MEGame.LMP => LMPUnrealObjectInfo.ObjectInfo.Classes,
                MEGame.UDK => UDKUnrealObjectInfo.ObjectInfo.Classes,
                _ => null
            };
        }

        public static Dictionary<string, ClassInfo> GetStructs(MEGame game)
        {
            return game switch
            {
                MEGame.ME1 => ME1UnrealObjectInfo.ObjectInfo.Structs,
                MEGame.ME2 => ME2UnrealObjectInfo.ObjectInfo.Structs,
                MEGame.ME3 => ME3UnrealObjectInfo.ObjectInfo.Structs,
                MEGame.LE1 => LE1UnrealObjectInfo.ObjectInfo.Structs,
                MEGame.LE2 => LE2UnrealObjectInfo.ObjectInfo.Structs,
                MEGame.LE3 => LE3UnrealObjectInfo.ObjectInfo.Structs,
                MEGame.LMP => LMPUnrealObjectInfo.ObjectInfo.Structs,
                MEGame.UDK => UDKUnrealObjectInfo.ObjectInfo.Structs,
                _ => null
            };
        }

        public static Dictionary<string, List<NameReference>> GetEnums(MEGame game)
        {
            return game switch
            {
                MEGame.ME1 => ME1UnrealObjectInfo.ObjectInfo.Enums,
                MEGame.ME2 => ME2UnrealObjectInfo.ObjectInfo.Enums,
                MEGame.ME3 => ME3UnrealObjectInfo.ObjectInfo.Enums,
                MEGame.LE1 => LE1UnrealObjectInfo.ObjectInfo.Enums,
                MEGame.LE2 => LE2UnrealObjectInfo.ObjectInfo.Enums,
                MEGame.LE3 => LE3UnrealObjectInfo.ObjectInfo.Enums,
                MEGame.LMP => LMPUnrealObjectInfo.ObjectInfo.Enums,
                MEGame.UDK => UDKUnrealObjectInfo.ObjectInfo.Enums,
                _ => null
            };
        }

        public static Dictionary<string, SequenceObjectInfo> GetSequenceObjects(MEGame game)
        {
            return game switch
            {
                MEGame.ME1 => ME1UnrealObjectInfo.ObjectInfo.SequenceObjects,
                MEGame.ME2 => ME2UnrealObjectInfo.ObjectInfo.SequenceObjects,
                MEGame.ME3 => ME3UnrealObjectInfo.ObjectInfo.SequenceObjects,
                MEGame.LE1 => LE1UnrealObjectInfo.ObjectInfo.SequenceObjects,
                MEGame.LE2 => LE2UnrealObjectInfo.ObjectInfo.SequenceObjects,
                MEGame.LE3 => LE3UnrealObjectInfo.ObjectInfo.SequenceObjects,
                MEGame.LMP => LMPUnrealObjectInfo.ObjectInfo.SequenceObjects,
                MEGame.UDK => UDKUnrealObjectInfo.ObjectInfo.SequenceObjects,
                _ => null
            };
        }

        public static ClassInfo generateClassInfo(ExportEntry export, bool isStruct = false, PackageCache packageCache = null)
        {
            if (export.ClassName != "ScriptStruct")
            {
                ExportEntry classExport = export.Class switch
                {
                    ExportEntry exportEntry => exportEntry,
                    ImportEntry importEntry => EntryImporter.ResolveImport(importEntry, packageCache),
                    _ => export
                };
                if (classExport is not null)
                {
                    return AddOrReplaceClassInDB(classExport.GetBinaryData<UClass>(packageCache), packageCache);
                }
            }

            return export.FileRef.Game switch
            {
                MEGame.ME1 when export.FileRef.Platform != MEPackage.GamePlatform.PS3 => ME1UnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.ME2 when export.FileRef.Platform != MEPackage.GamePlatform.PS3 => ME2UnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.ME1 when export.FileRef.Platform == MEPackage.GamePlatform.PS3 => ME3UnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.ME2 when export.FileRef.Platform == MEPackage.GamePlatform.PS3 => ME3UnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.ME3 => ME3UnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.UDK => UDKUnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.LE1 => LE1UnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.LE2 => LE2UnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.LE3 => LE3UnrealObjectInfo.generateClassInfo(export, isStruct),
                MEGame.LMP => LMPUnrealObjectInfo.generateClassInfo(export, isStruct), 
                _ => null
            };
        }

        internal static ClassInfo AddOrReplaceClassInDB(UClass uClass, PackageCache packageCache = null)
        {
            ExportEntry export = uClass.Export;
            IMEPackage pcc = export.FileRef;
            MEGame game = pcc.Game;
            var classInfo = new ClassInfo
            {
                baseClass = export.SuperClassName,
                exportIndex = export.UIndex,
                ClassName = export.ObjectName.Instanced,
                isAbstract = Enums.Has(uClass.ClassFlags, UnrealFlags.EClassFlags.Abstract),
                pccPath = pcc.FilePath.Contains("BioGame", StringComparison.InvariantCultureIgnoreCase)
                    ? pcc.FilePath[(pcc.FilePath.LastIndexOf("BIOGame", StringComparison.InvariantCultureIgnoreCase) + 8)..]
                    : pcc.FilePath,

                // Populated only at runtime ---
                forcedExport = uClass.Export.IsForcedExport,
                instancedFullPath = uClass.Export.InstancedFullPath,
            };

            Dictionary<string, ClassInfo> classInfos = GetClasses(game);
            if (export.SuperClass is not null && !classInfos.ContainsKey(classInfo.baseClass))
            {
                ExportEntry classExport = export.SuperClass switch
                {
                    ExportEntry exportEntry => exportEntry,
                    ImportEntry importEntry => EntryImporter.ResolveImport(importEntry, packageCache),
                    _ => throw new ArgumentOutOfRangeException()
                };
                if (classExport is not null)
                {
                    AddOrReplaceClassInDB(classExport.GetBinaryData<UClass>());
                }
            }

            ParseChildren(uClass, classInfo, GetStructs(game), GetEnums(game));

            classInfos[classInfo.ClassName] = classInfo;

            return classInfo;

            static void ParseChildren(UStruct uStruct, ClassInfo info, Dictionary<string, ClassInfo> structs, Dictionary<string, List<NameReference>> enums)
            {
                IMEPackage pcc = uStruct.Export.FileRef;
                int childUIndex = uStruct.Children;
                while (childUIndex > 0)
                {
                    var childExport = pcc.GetUExport(childUIndex);
                    var field = (UField)ObjectBinary.From(childExport);
                    switch (field)
                    {
                        case UEnum uEnum:
                            enums[childExport.ObjectName.Instanced] = uEnum.Names[..^1].ToList();
                            break;
                        case UScriptStruct uScriptStruct:
                            var structInfo = new ClassInfo
                            {
                                baseClass = childExport.SuperClassName,
                                exportIndex = childUIndex,
                                ClassName = childExport.ObjectName.Instanced,
                                pccPath = info.pccPath
                            };
                            ParseChildren(uScriptStruct, structInfo, structs, enums);
                            structs[structInfo.ClassName] = structInfo;
                            break;
                        case UProperty uProperty:
                            PropertyType? type = null;
                            string reference = null;
                            switch (uProperty)
                            {
                                case UBoolProperty:
                                    type = PropertyType.BoolProperty;
                                    break;
                                case UFloatProperty:
                                    type = PropertyType.FloatProperty;
                                    break;
                                case UIntProperty:
                                    type = PropertyType.IntProperty;
                                    break;
                                case UStringRefProperty:
                                    type = PropertyType.StringRefProperty;
                                    break;
                                case UStrProperty:
                                    type = PropertyType.StrProperty;
                                    break;
                                case UNameProperty:
                                    type = PropertyType.NameProperty;
                                    break;
                                case UDelegateProperty:
                                    type = PropertyType.DelegateProperty;
                                    break;
                                //case UBioMask4Property:
                                case UByteProperty uByteProperty:
                                    type = PropertyType.ByteProperty;
                                    reference = pcc.getObjectName(uByteProperty.Enum);
                                    break;
                                case UClassProperty uClassProperty:
                                    type = PropertyType.ObjectProperty;
                                    reference = pcc.getObjectName(uClassProperty.ClassRef);
                                    break;
                                //case UComponentProperty:
                                //case UInterfaceProperty:
                                case UObjectProperty uObjectProperty:
                                    type = PropertyType.ObjectProperty;
                                    reference = pcc.getObjectName(uObjectProperty.ObjectRef);
                                    break;
                                case UStructProperty uStructProperty:
                                    type = PropertyType.StructProperty;
                                    reference = pcc.getObjectName(uStructProperty.Struct);
                                    break;
                                case UArrayProperty uArrayProperty:
                                    type = PropertyType.ArrayProperty;
                                    switch (ObjectBinary.From(pcc.GetUExport(uArrayProperty.ElementType)))
                                    {
                                        case UBoolProperty:
                                            reference = nameof(PropertyType.BoolProperty);
                                            break;
                                        case UDelegateProperty:
                                            reference = nameof(PropertyType.DelegateProperty);
                                            break;
                                        case UFloatProperty:
                                            reference = nameof(PropertyType.FloatProperty);
                                            break;
                                        case UIntProperty:
                                            reference = nameof(PropertyType.IntProperty);
                                            break;
                                        case UNameProperty:
                                            reference = nameof(PropertyType.NameProperty);
                                            break;
                                        case UStringRefProperty:
                                            reference = nameof(PropertyType.StringRefProperty);
                                            break;
                                        case UStrProperty:
                                            reference = nameof(PropertyType.StrProperty);
                                            break;
                                        case UByteProperty uByteProperty:
                                            int enumUIdx = uByteProperty.Enum;
                                            reference = enumUIdx == 0 ? nameof(PropertyType.ByteProperty) : pcc.getObjectName(enumUIdx);
                                            break;
                                        case UObjectProperty uObjectProperty:
                                            reference = pcc.getObjectName(uObjectProperty.ObjectRef);
                                            break;
                                        case UStructProperty uStructProperty:
                                            reference = pcc.getObjectName(uStructProperty.Struct);
                                            break;
                                        default:
                                            throw new ArgumentOutOfRangeException();
                                    }
                                    break;
                            }
                            if (type is not null)
                            {
                                bool transient = Enums.Has(uProperty.PropertyFlags, UnrealFlags.EPropertyFlags.Transient);
                                // Key by the NameReference itself, not its Instanced string: the implicit
                                // string -> NameReference conversion doesn't split "_N" suffixes, so
                                // "Unnamed_1" would become ("Unnamed_1", 0) and never match the ("Unnamed", 2)
                                // that real property tags carry - RemoveIncompatibleProperties then strips
                                // every numbered member (e.g. LightingChannels.Unnamed_1) on cross-game ports.
                                info.properties.Add(childExport.ObjectName, new PropertyInfo((PropertyType)type, reference, transient, uProperty.ArraySize));
                            }
                            break;
                    }

                    childUIndex = field.Next;
                }
            }
        }

        public static Property GetDefaultProperty(MEGame game, NameReference propName, PropertyInfo propInfo, PackageCache packageCache, IMEPackage package, bool stripTransients = true, bool isImmutable = false)
        {
            return propInfo.Type switch
            {
                PropertyType.IntProperty => new IntProperty(0, propName),
                PropertyType.FloatProperty => new FloatProperty(0f, propName),
                PropertyType.DelegateProperty => new DelegateProperty("None", 0),
                PropertyType.ObjectProperty => new ObjectProperty(0, propName),
                PropertyType.InterfaceProperty => new ObjectProperty(0, propName),
                PropertyType.ComponentProperty => new ObjectProperty(0, propName),
                PropertyType.NameProperty => new NameProperty("None", propName),
                PropertyType.BoolProperty => new BoolProperty(false, propName),
                PropertyType.ByteProperty when propInfo.IsEnumProp() => new EnumProperty(propInfo.Reference, game, propName),
                PropertyType.ByteProperty => new ByteProperty(0, propName),
                PropertyType.StrProperty => new StrProperty("", propName),
                PropertyType.StringRefProperty => new StringRefProperty(propName),
                PropertyType.BioMask4Property => new BioMask4Property(0, propName),
                PropertyType.ArrayProperty => GetArrayType(game, propInfo) switch
                {
                    ArrayType.Object => new ArrayProperty<ObjectProperty>(propName),
                    ArrayType.Name => new ArrayProperty<NameProperty>(propName),
                    ArrayType.Enum => new ArrayProperty<EnumProperty>(propName),
                    ArrayType.Struct => new ArrayProperty<StructProperty>(propName),
                    ArrayType.Bool => new ArrayProperty<BoolProperty>(propName),
                    ArrayType.String => new ArrayProperty<StrProperty>(propName),
                    ArrayType.Float => new ArrayProperty<FloatProperty>(propName),
                    ArrayType.Int => new ArrayProperty<IntProperty>(propName),
                    ArrayType.Byte => new ImmutableByteArrayProperty(propName),
                    _ => null
                },
                PropertyType.StructProperty => new StructProperty(propInfo.Reference, getDefaultStructValue(game, propInfo.Reference, stripTransients, package, packageCache), propName,
                    isImmutable || IsImmutable(propInfo.Reference, game)),
                PropertyType.None => null,
                PropertyType.Unknown => null,
                _ => null
            };
        }

        public static List<string> GetSequenceObjectInfoInputLinks(MEGame game, string className)
        {
            Dictionary<string, SequenceObjectInfo> seqObjs = GetSequenceObjects(game);
            Dictionary<string, ClassInfo> classInfos = GetClasses(game);
            while (true)
            {
                if (seqObjs is not null && seqObjs.TryGetValue(className, out SequenceObjectInfo seqInfo))
                {
                    if (seqInfo.inputLinks != null)
                    {
                        return seqObjs[className].inputLinks;
                    }
                    if (classInfos.TryGetValue(className, out ClassInfo info) && info.baseClass != "Object" && info.baseClass != "Class")
                    {
                        className = info.baseClass;
                        continue;
                    }
                }
                return null;
            }
        }

        // Shared global methods for loading custom data

        /// <summary>
        /// Generates sequence object information from a sequence object's class DEFAULTS. The information is installed into the infos object if not present already.
        /// </summary>
        /// <param name="exportEntry"></param>
        /// <param name="infos"></param>
        public static void GenerateSequenceObjectInfoForClassDefaults(ExportEntry exportEntry, Dictionary<string, SequenceObjectInfo> infos = null)
        {
            if (infos == null)
            {
                infos = GetSequenceObjects(exportEntry.Game);
                if (infos is null)
                {
                    throw new ArgumentOutOfRangeException($"{nameof(GenerateSequenceObjectInfoForClassDefaults)}() does not accept export for game {exportEntry.Game}");
                }
            }

            string className = exportEntry.ClassName;
            if (!infos.TryGetValue(className, out SequenceObjectInfo seqObjInfo))
            {
                seqObjInfo = new SequenceObjectInfo();
                infos.Add(className, seqObjInfo);
            }

            int objInstanceVersion = exportEntry.GetProperty<IntProperty>("ObjInstanceVersion");
            if (objInstanceVersion > seqObjInfo.ObjInstanceVersion)
            {
                seqObjInfo.ObjInstanceVersion = objInstanceVersion;
            }

            if (seqObjInfo.inputLinks is null && exportEntry.IsDefaultObject)
            {
                List<string> inputLinks = generateSequenceObjectInfo(exportEntry);
                seqObjInfo.inputLinks = inputLinks;
            }
        }

        //call on the _Default object
        private static List<string> generateSequenceObjectInfo(ExportEntry export)
        {
            var inLinks = export.GetProperty<ArrayProperty<StructProperty>>("InputLinks");
            if (inLinks != null)
            {
                var inputLinks = new List<string>();
                foreach (var seqOpInputLink in inLinks)
                {
                    inputLinks.Add(seqOpInputLink.GetProp<StrProperty>("LinkDesc").Value);
                }
                return inputLinks;
            }

            return null;
        }

        /// <summary>
        /// Installs a ClassInfo object into the respective game's Classes list. Overwrites the existing one if it's already defined.
        /// </summary>
        /// <param name="className"></param>
        /// <param name="info"></param>
        /// <param name="game"></param>
        public static void InstallCustomClassInfo(string className, ClassInfo info, MEGame game)
        {
            var classes = GetClasses(game) ?? throw new ArgumentOutOfRangeException($"{nameof(InstallCustomClassInfo)}() does not accept game {game}");
            classes[className] = info;
        }

        public static string GetExpectedClassTypeForObjectProperty(ExportEntry entry, ObjectProperty op, string containingClassOrStructName, Property parentProperty)
        {
            if (parentProperty is ArrayProperty<ObjectProperty> apop)
            {
                // Try to get the type of object array
                // This code doesn't work for nested structs as the containing class is different
                PropertyInfo p = GlobalUnrealObjectInfo.GetPropertyInfo(entry.FileRef.Game, parentProperty.Name, entry.ClassName, containingExport: entry);
                if (p != null)
                {
                    return p.Reference;
                }
            }
            else
            {
                // Object Property
                string propType = op.InternalPropType.ToString();
                if (op.Name.Name != null)
                {
                    string container = entry.ClassName;
                    if (parentProperty is StructProperty psp)
                    {
                        container = psp.StructType;
                    }

                    var type = GlobalUnrealObjectInfo.GetPropertyInfo(entry.Game, op.Name, container,
                        containingExport: entry);
                    if (type != null)
                    {
                        return type.Reference;
                    }
                }
                else
                {
                    return propType;
                }
            }

            return null; // We don't know

            /*
            var referencedEntry = op.ResolveToEntry(entry.FileRef);
            //if (referencedEntry.FullPath.Equals(@"SFXGame.BioDeprecated", StringComparison.InvariantCulture)) return; //This will appear as wrong even though it's technically not
            //if (entry.FileRef.Game == MEGame.ME2)
            //{
            //    if (op.Name == "m_oAreaMap" && referencedEntry.ClassName == @"BioSWF") return; //This will appear as wrong even though it's technically not (deprecated leftover)
            //    if (op.Name == "AIController" && referencedEntry.ObjectName.Name.StartsWith("BioAI_")) return; //These are all deprecated. A few things use them still but the inheritance is wrong
            //    if (op.Name == "TrackingSound" && entry.ClassName == "SFXSeqAct_SecurityCam" && referencedEntry.ClassName == "WwiseEvent") return; // Appears to be incorrect in vanilla. Don't report it as an issue
            //}

            var propInfo = GlobalUnrealObjectInfo.GetPropertyInfo(entry.Game, op.Name.Instanced ?? parentPropertyName, containingClassOrStructName, containingExport: entry as ExportEntry);
            var customClassInfos = new Dictionary<string, ClassInfo>();

            if (referencedEntry != null && referencedEntry.ClassName == @"Class" && op.Value > 0)
            {

                // Make sure we have info about this class.
                var lookupEnt = referencedEntry as ExportEntry;
                while (lookupEnt != null && lookupEnt.IsClass && !GlobalUnrealObjectInfo.GetClasses(entry.FileRef.Game).ContainsKey(lookupEnt.ObjectName))
                {
                    // Needs dynamically generated
                    var cc = GlobalUnrealObjectInfo.generateClassInfo(lookupEnt);
                    customClassInfos[lookupEnt.ObjectName] = cc;
                    lookupEnt = lookupEnt.Parent as ExportEntry;
                }

                // If we did not pull it previously, we should try again with our custom info.
                if (propInfo == null && customClassInfos.Any())
                {
                    propInfo = GlobalUnrealObjectInfo.GetPropertyInfo(entry.Game, op.Name,
                        containingClassOrStructName, customClassInfos[referencedEntry.ObjectName],
                        containingExport: entry as ExportEntry);
                }
            }

            if (propInfo != null && propInfo.Reference != null)
            {
                return propInfo.Reference;
            }

            return null; // We don't know
            */
        }

        public static void AddIntrinsicClasses(Dictionary<string, ClassInfo> classes, MEGame game)
        {
            string corePath = game switch
            {
                MEGame.UDK => @"Script\Core.u",
                MEGame.ME1 => @"CookedPC\Core.u",
                MEGame.ME2 => @"CookedPC\Core.pcc",
                _ => @"CookedPCConsole\Core.pcc"
            };
            string enginePath = game switch
            {
                MEGame.UDK => @"Script\Engine.u",
                MEGame.ME1 => @"CookedPC\Engine.u",
                MEGame.ME2 => @"CookedPC\Engine.pcc",
                _ => @"CookedPCConsole\Engine.pcc"
            };

            if (game >= MEGame.ME3)
            {
                AddCore("Package", "Object");
            }

            AddCore("Field", "Object");
            AddCore("Struct", "Field");
            AddCore("ScriptStruct", "Struct");
            AddCore("State", "Struct");
            AddCore("Function", "Struct");
            AddCore("Enum", "Field");
            AddCore("Const", "Field");
            // UClass : UState is correct, but adding it here causes an infinite loop in getPropertyInfo.
            // IsA special casses Class, which doesn't effect property lookup.
            //AddCore("Class", "State");

            AddCore("Property", "Field");
            AddCore("ByteProperty", "Property");
            AddCore("IntProperty", "Property");
            AddCore("BoolProperty", "Property");
            AddCore("FloatProperty", "Property");
            AddCore("ObjectProperty", "Property");
            AddCore("ComponentProperty", "Property");
            AddCore("ClassProperty", "Property");
            AddCore("InterfaceProperty", "Property");
            AddCore("NameProperty", "Property");
            AddCore("StrProperty", "Property");
            AddCore("ArrayProperty", "Property");
            AddCore("MapProperty", "Property");
            AddCore("StructProperty", "Property");
            AddCore("DelegateProperty", "Property");
            AddCore("StringRefProperty", "Property");

            if (game is not MEGame.UDK)
            {
                AddCore("BioMask4Property", "ByteProperty");
            }

            if (game.IsLEGame())
            {
                // Exists in executable but is not in any package file, so was not exposed to packages.
                AddCore("ObjectRedirector", "Object");
            }

            classes["LevelBase"] = new ClassInfo
            {
                baseClass = "Object",
                pccPath = enginePath
            };
            classes["Level"] = new ClassInfo
            {
                baseClass = "LevelBase",
                pccPath = enginePath
            };
            classes["PendingLevel"] = new ClassInfo
            {
                baseClass = "LevelBase",
                pccPath = enginePath
            };
            classes["Model"] = new ClassInfo
            {
                baseClass = "Object",
                pccPath = enginePath
            };
            classes["World"] = new ClassInfo
            {
                baseClass = "Object",
                pccPath = enginePath
            };
            classes["Polys"] = new ClassInfo
            {
                baseClass = "Object",
                pccPath = enginePath
            };
            classes["GuidCache"] = new ClassInfo
            {
                baseClass = "Object",
                pccPath = enginePath
            };
            classes["ShaderCache"] = new ClassInfo
            {
                baseClass = "Object",
                pccPath = enginePath
            };


            void AddCore(string className, string baseClass)
            {
                classes[className] = new ClassInfo
                {
                    baseClass = baseClass,
                    pccPath = corePath
                };
            }
        }
    }
}
