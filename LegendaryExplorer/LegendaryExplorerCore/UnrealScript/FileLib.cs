using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorerCore.DebugTools;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using LegendaryExplorerCore.UnrealScript.Analysis.Symbols;
using LegendaryExplorerCore.UnrealScript.Analysis.Visitors;
using LegendaryExplorerCore.UnrealScript.Compiling.Errors;
using LegendaryExplorerCore.UnrealScript.Decompiling;
using LegendaryExplorerCore.UnrealScript.Language.Tree;

namespace LegendaryExplorerCore.UnrealScript
{
    /// <summary>
    /// Contains a symbol table for an IMEPackage that is used for compilation and decompilation of UnrealScript.
    /// Must be initialized before use (with <see cref="Initialize"/> or <see cref="InitializeAsync"/>).
    /// Once initialized, use <see cref="ReInitializeFile"/> to update the symbol table to reflect changes made to the IMEPackage.
    /// A <see cref="FileLib"/> can only be used in the compilation or decompilation of objects in the same IMEPackage that is was created for.
    /// </summary>
    public class FileLib : IWeakPackageUser, IDisposable
    {
        private SymbolTable _symbols;
        internal SymbolTable GetSymbolTable()
        {
            lock (_initializationLock)
            {
                return _isInitialized ? _symbols?.Clone() : null;
            }
        }

        internal SymbolTable ReadonlySymbolTable
        {
            get
            {
                lock (_initializationLock)
                {
                    return _isInitialized ? _symbols : null;
                }
            }
        }

        private readonly Lock _initializationLock = new();

        private SymbolTable _baseSymbols;

        private bool _isInitialized;
        /// <summary>
        /// If this is false, the <see cref="FileLib"/> cannot be used.
        /// </summary>
        public bool IsInitialized
        {
            get
            {
                lock (_initializationLock)
                {
                    return _isInitialized;
                }
            }
        }

        /// <summary>
        /// True if initialization failed. Can, in combination with <see cref="IsInitialized"/>, be used to distinguish between a <see cref="FileLib"/> that hasn't been initialized, and one that failed to initialize.
        /// </summary>
        public bool HadInitializationError { get; private set; }

        /// <summary>
        /// A log of warnings or errors that occured during initialization.
        /// </summary>
        public MessageLog InitializationLog;

        public event Action<bool> InitializationStatusChange;

        /// <summary>
        /// The <see cref="IMEPackage"/> that this <see cref="FileLib"/> is associated with.
        /// </summary>
        public IMEPackage Pcc { get; private set; }

        /// <summary>
        /// Creates a <see cref="FileLib"/> for an <see cref="IMEPackage"/>.
        /// </summary>
        /// <param name="pcc">The <see cref="IMEPackage"/> this <see cref="FileLib"/> is for.</param>
        /// <param name="useAutoReinitialization">Optional: Use the <see cref="IWeakPackageUser"/> package change notification system
        /// to automatically call <see cref="ReInitializeFile"/>. Should only be used in the context of a UI compiler. If in doubt, leave it false.</param>
        public FileLib(IMEPackage pcc, bool useAutoReinitialization = false)
        {
            Pcc = pcc;
            if (useAutoReinitialization)
            {
                pcc.WeakUsers.Add(this);
            }
            if (!pcc.Game.IsLEGame() && !pcc.Game.IsOTGame() && pcc.Game is not MEGame.UDK)
            {
                throw new ArgumentOutOfRangeException(nameof(pcc), $"Cannot compile scripts for this game version: {pcc.Game}");
            }
        }

        /// <summary>
        /// Initializes the FileLib asynchronously.
        /// </summary>
        /// <returns>A Task that represents the asynchronous initialization operation and wraps a <see cref="bool"/> indicating whether initialization was succesful.</returns>
        /// <inheritdoc cref="Initialize"/>
        public async Task<bool> InitializeAsync(UnrealScriptOptionsPackage usop, bool canUseBinaryCache = true)
        {
            if (IsInitialized)
            {
                return true;
            }

            return await Task.Run(() => Initialize(usop, canUseBinaryCache));
        }

        /// <summary>
        /// Initializes the FileLib. This can potentially take a few seconds.
        /// </summary>
        /// <param name="usop">Options package that is used internally to change behavior of the LEC UnrealScript system.</param>
        /// <param name="canUseBinaryCache">Optional: Cache <see cref="ObjectBinary"/>s during initialization. Defaults to <c>true</c>.
        /// Caching speeds up initialization and any decompilation operations using this <see cref="FileLib"/>, at the cost of greater memory usage.</param>
        /// <returns>A <see cref="bool"/> indicating whether initialization was successful. This value will also be in <see cref="IsInitialized"/>.</returns>
        public bool Initialize(UnrealScriptOptionsPackage usop, bool canUseBinaryCache = true) => InternalInitialize(usop, canUseBinaryCache);

        //if additionalClasses is passed to this method, the FileLib cannot be used normally! It should only be used for compiling those classes 
        internal bool InternalInitialize(UnrealScriptOptionsPackage usop, bool canUseBinaryCache = true, IEnumerable<Class> additionalClasses = null)
        {
            if (IsInitialized) return true;

            bool success = false;
            lock (_initializationLock)
            {
                if (_isInitialized)
                {
                    return true;
                }

                if (PrivateInitialize(usop, canUseBinaryCache, additionalClasses))
                {
                    HadInitializationError = false;
                    _isInitialized = true;

                    success = true;
                }
                else
                {
                    HadInitializationError = true;
                    _isInitialized = false;
                    _symbols = null;
                    _baseSymbols = null;
                    _cacheEnabled = false;
                    objBinCache.Clear();
                }
            }

            InitializationStatusChange?.Invoke(true);
            return success;
        }

        /// <summary>
        /// Disposes this <see cref="FileLib"/>. Non-critical, nothing will leak if this isn't disposed.
        /// </summary>
        public void Dispose()
        {
            Pcc?.WeakUsers.Remove(this);
            objBinCache.Clear();
        }

        public static string[] BaseFileNames(MEGame game) => game switch
        {
            MEGame.ME3 => ["Core.pcc", "Engine.pcc", "GameFramework.pcc", "GFxUI.pcc", "WwiseAudio.pcc", "SFXOnlineFoundation.pcc", "SFXGame.pcc"],
            MEGame.ME2 => ["Core.pcc", "Engine.pcc", "GameFramework.pcc", "GFxUI.pcc", "WwiseAudio.pcc", "SFXOnlineFoundation.pcc", "PlotManagerMap.pcc", "SFXGame.pcc", "Startup_INT.pcc"],
            MEGame.ME1 => ["Core.u", "Engine.u", "GameFramework.u", "PlotManagerMap.u", "BIOC_Base.u"],
            MEGame.LMP => ["Core.pcc", "Engine.pcc", "GameFramework.pcc", "GFxUI.pcc", "WwiseAudio.pcc", "SFXOnlineFoundation.pcc", "SFXGame.pcc", "BIOP_MP_COMMON.pcc"],
            MEGame.LE3 => ["Core.pcc", "Engine.pcc", "GameFramework.pcc", "GFxUI.pcc", "WwiseAudio.pcc", "SFXOnlineFoundation.pcc", "SFXGame.pcc"],
            MEGame.LE2 => ["Core.pcc", "Engine.pcc", "GFxUI.pcc", "WwiseAudio.pcc", "SFXOnlineFoundation.pcc", "PlotManagerMap.pcc", "SFXGame.pcc", "Startup_INT.pcc"],
            MEGame.LE1 => ["Core.pcc", "Engine.pcc", "GFxUI.pcc", "PlotManagerMap.pcc", "SFXOnlineFoundation.pcc", "SFXGame.pcc", "SFXStrategicAI.pcc", "SFXGameContent_Powers.pcc"],
            MEGame.UDK => ["Core.u", "Engine.u", "GFxUI.u", "GameFramework.u", "UnrealEd.u", "OnlineSubsystemPC.u", "UDKBase.u"],
            _ => throw new ArgumentOutOfRangeException(nameof(game))
        };

        public static IEnumerable<string> PackagesWithTopLevelClasses(MEGame game)
        {
            var basefiles = BaseFileNames(game);
            if (game is MEGame.LE1)
            {
                return basefiles.Concat(["SFXGameContent_Powers.pcc", "SFXVehicleResources.pcc", "SFXWorldResources.pcc"]);
            }
            return basefiles;
        }

        [Obsolete("Filelib architecture has changed, and this no longer does anything.", true)]
        public static void FreeLibs() { }

        //only use from within _initializationLock!
        private bool PrivateInitialize(UnrealScriptOptionsPackage usop, bool canUseCache = true, IEnumerable<Class> additionalClasses = null)
        {
            bool packageCacheIsLocal = false;
            try
            {
                if (usop.Cache == null)
                {
                    usop.Cache = new PackageCache { AlwaysOpenFromDisk = false };
                    packageCacheIsLocal = true;
                }
                
                //LECLog.Information($@"Game Root Path for FileLib Init: {usop.GamePathOverride ?? "null"}. Has package cache: {!packageCacheIsLocal}, File: {Pcc.FileNameNoExtension}, Game: {Pcc.Game}");
                GameRootPath = usop.GamePathOverride; // This is cached because it's a pain to lookup later and requires tons of variable passing

                InitializationLog = new MessageLog();
                _cacheEnabled = false; // defaults to false, can be enabled if init works.
                _baseSymbols = null;
                var gameFiles = MELoadedFiles.GetFilesLoadedInGame(Pcc.Game, gameRootOverride: usop.GamePathOverride);
                string[] baseFileNames = BaseFileNames(Pcc.Game);
                bool isBaseFile = false;

                bool supportsPostLoad = true;
                // Do not load files that appear after ours if we are part of the base file set (e.g. engine should not resolve startup)
                if (baseFileNames.IndexOf(Path.GetFileName(Pcc.FilePath)) is var fileNameIdx and >= 0)
                {
                    isBaseFile = true;
                    baseFileNames = baseFileNames.Slice(0, fileNameIdx);
                    supportsPostLoad = false;
                }

                // Add LECLData for custom classes
                if (supportsPostLoad && Pcc.LECLTagData != null)
                {
                    baseFileNames = baseFileNames.Concat(Pcc.LECLTagData.ImportHintFiles).ToArray();
                }
                if (!isBaseFile && baseFileNames.Length > 0 && usop.BaseFilesFileLib is { IsInitialized: true } baseFilesLib && baseFilesLib.Pcc.Game == Pcc.Game
                    && baseFilesLib.Pcc.FilePath.EndsWith(baseFileNames[^1], StringComparison.OrdinalIgnoreCase))
                {
                    _baseSymbols = baseFilesLib.GetSymbolTable();
                }
                else
                {
                    foreach (string fileName in baseFileNames)
                    {
                        if (usop.CustomFileResolver != null && usop.CustomFileResolver.Invoke(fileName, usop.Cache) != null)
                        {
                            // Custom resolution, given a cache, will be relatively fast on a second invocation
                            if (!ResolveAllClassesInPackage(usop.CustomFileResolver.Invoke(fileName, usop.Cache), ref _baseSymbols, InitializationLog, usop))
                            {
                                return false;
                            }
                        }
                        else if (gameFiles.TryGetValue(fileName, out var path) && File.Exists(path))
                        {
                            IMEPackage pcc = usop.Cache.GetCachedPackage(path, true);
                            if (!ResolveAllClassesInPackage(pcc, ref _baseSymbols, InitializationLog, usop))
                            {
                                return false;
                            }
                        }
                        else
                        {
                            InitializationLog.LogError($"Could not find required base file: {fileName}");
                            return false;
                        }
                    }
                }
                if (!isBaseFile)
                {
                    var associatedFiles = EntryImporter.GetPossibleAssociatedFiles(Pcc, includeNonBioPRelated: false);
                    switch (Pcc.Game)
                    {
                        case MEGame.ME3:
                            {
                                associatedFiles.Remove("BIOP_MP_COMMON.pcc");
                                if (Pcc.FindEntry("SFXGameMPContent") is { ClassName: "Package" } mpContentPackage && mpContentPackage.GetChildren<ImportEntry>().Any())
                                {
                                    associatedFiles.Add("BIOP_MP_COMMON.pcc");
                                }
                                if (Pcc.FindEntry("SFXGameContentDLC_CON_MP2") is { ClassName: "Package" })
                                {
                                    associatedFiles.Add("Startup_DLC_CON_MP2_INT.pcc");
                                }
                                if (Pcc.FindEntry("SFXGameContentDLC_CON_MP3") is { ClassName: "Package" })
                                {
                                    associatedFiles.Add("Startup_DLC_CON_MP3_INT.pcc");
                                }
                                if (Pcc.FindEntry("SFXGameContentDLC_CON_MP4") is { ClassName: "Package" })
                                {
                                    associatedFiles.Add("Startup_DLC_CON_MP4_INT.pcc");
                                }
                                if (Pcc.FindEntry("SFXGameContentDLC_CON_MP5") is { ClassName: "Package" })
                                {
                                    associatedFiles.Add("Startup_DLC_CON_MP5_INT.pcc");
                                }
                                break;
                            }
                        case MEGame.ME2 when Pcc.FindImport("IpDrv") is not null:
                            associatedFiles.Add("IpDrv.pcc");
                            break;
                    }
                    if (Pcc.Game.IsGame3() && EntryImporter.IsPostLoadFile(Pcc.FilePath, Pcc.Game))
                    {
                        associatedFiles.Add("BIO_COMMON.pcc");
                    }
                    foreach (string fileName in Enumerable.Reverse(associatedFiles))
                    {
                        if (usop.CustomFileResolver != null && usop.CustomFileResolver.Invoke(fileName, usop.Cache) != null)
                        {
                            // Custom resolution, given a cache, will be relatively fast on a second invocation
                            if (!ResolveAllClassesInPackage(usop.CustomFileResolver.Invoke(fileName, usop.Cache), ref _baseSymbols, InitializationLog, usop))
                            {
                                return false;
                            }
                        }
                        else if (gameFiles.TryGetValue(fileName, out string path) && File.Exists(path))
                        {
                            IMEPackage pcc = usop.Cache.GetCachedPackage(path, true);
                            if (!ResolveAllClassesInPackage(pcc, ref _baseSymbols, InitializationLog, usop))
                            {
                                return false;
                            }
                        }
                    }
                }
                _symbols = _baseSymbols?.Clone();
                _cacheEnabled = canUseCache;
                return ResolveAllClassesInPackage(Pcc, ref _symbols, InitializationLog, usop, additionalClasses: additionalClasses);
            }
            catch when (!LegendaryExplorerCoreLib.IsDebug)
            {
                return false;
            }
            finally
            {
                if (packageCacheIsLocal)
                {
                    usop.Cache.Dispose();
                    usop.Cache = null;
                }
            }
        }

#if DEBUG
        /// <summary>
        /// This is used in the debugger to see if this object is the same as another filelib
        /// </summary>
        public Guid ObjectGuid = Guid.NewGuid();
#endif

        /// <summary>
        /// Re-Initializes the <see cref="FileLib"/> to reflect changes made to the <see cref="IMEPackage"/> since Initialization.
        /// If this <see cref="FileLib"/> is used for multiple compilation operations, this method should be called between each one.
        /// (There are some situations where it may not be strictly necessary to re-initialize between compilations,
        /// but you should only do that if you understand the compiler well enough to have figured out what those situations are.)
        /// </summary>
        /// <returns>A <see cref="bool"/> indicating whether initialization was successful. This value will also be in <see cref="IsInitialized"/>.</returns>
        public bool ReInitializeFile(UnrealScriptOptionsPackage usop)
        {
            lock (_initializationLock)
            {
                // Do not expose a partially rebuilt symbol table to the decompiler.
                _isInitialized = false;
                objBinCache.Clear();
                _symbols = _baseSymbols?.Clone();
                if (ResolveAllClassesInPackage(Pcc, ref _symbols, InitializationLog, usop))
                {
                    HadInitializationError = false;
                    _isInitialized = true;
                }
                else
                {
                    HadInitializationError = true;
                    _isInitialized = false;
                    _symbols = null;
                    objBinCache.Clear();
                }
            }
            return IsInitialized;
        }

        internal SymbolTable CreateSymbolTableWithClass(Class classOverride, MessageLog logOverride, UnrealScriptOptionsPackage usop)
        {
            SymbolTable symbols = _baseSymbols?.Clone();
            var packageCache = new PackageCache();
            ResolveAllClassesInPackage(Pcc, ref symbols, logOverride, usop, classOverride);
            return symbols;
        }

        void IWeakPackageUser.HandleUpdate(List<PackageUpdate> updates)
        {
            if (_symbols is null)
            {
                return;
            }
            foreach (PackageUpdate update in updates.Where(u => u.Change.Has(PackageChange.Export)))
            {
                if (Pcc.GetEntry(update.Index) is ExportEntry exp && exp.IsScriptExport())
                {
                    ReInitializeFile(new UnrealScriptOptionsPackage() { GamePathOverride = GameRootPath}); // We can't use custom resolver here unfortunately. Should we cache the last used USOP?
                    InitializationStatusChange?.Invoke(true);
                    return;
                }
            }
        }

        private bool ResolveAllClassesInPackage(IMEPackage pcc, ref SymbolTable symbols, MessageLog log, UnrealScriptOptionsPackage usop, Class classOverride = null, IEnumerable<Class> additionalClasses = null)
        {
            objBinCache.Clear();
            var realPcc = Pcc;
            Pcc = pcc;
            try
            {
                string fileName = Path.GetFileNameWithoutExtension(pcc.FilePath);
#if DEBUGSCRIPT
                string dumpFolderPath = Path.Combine(MEDirectories.GetDefaultGamePath(pcc.Game), "ScriptDump", fileName);
                Directory.CreateDirectory(dumpFolderPath);
#endif
                LECLog.Debug($"{fileName}: Beginning Parse.");
                var classes = new List<(Class ast, string scriptText)>();
                foreach (ExportEntry export in pcc.Exports.Where(exp => exp.IsClass))
                {
                    string scriptText = "";
                    try
                    {
                        Class cls;
                        bool isClassOverride = false;
                        if (classOverride != null && export.ObjectNameString.CaseInsensitiveEquals(classOverride.Name))
                        {
                            cls = classOverride;
                            classOverride = null;
                            isClassOverride = true;
                        }
                        else
                        {
                            var uClass = GetCachedObjectBinary<UClass>(export, usop);
                            cls = ScriptObjectToASTConverter.ConvertClass(uClass, false, this, usop);

                            //don't do this if we're just adding a new class to the db
                            if (classOverride is null)
                            {
                                GlobalUnrealObjectInfo.AddOrReplaceClassInDB(uClass, usop?.Cache);
                            }
                        }
                        log.CurrentClass = cls;
                        if (!cls.IsFullyDefined)
                        {
                            continue;
                        }
#if DEBUGSCRIPT
                        var codeBuilder = new CodeBuilderVisitor();
                        cls.AcceptVisitor(codeBuilder);
                        scriptText = codeBuilder.GetOutput();
                        File.WriteAllText(Path.Combine(dumpFolderPath, $"{cls.Name}.uc"), scriptText);
                        var parser = new ClassOutlineParser(new TokenStream<string>(new StringLexer(scriptText, log)), log);
                        cls = parser.TryParseClass();
                        if (cls == null || log.Content.Any())
                        {
                            DisplayError(scriptText, log.ToString());
                            return false;
                        }
#endif
                        if (pcc.Game <= MEGame.ME2 && export.ObjectName == "Package")
                        {
                            symbols.TryGetType("Class", out Class classClass);
                            classClass.OuterClass = cls;
                        }
                        if (export.ObjectName == "Object")
                        {
                            symbols = SymbolTable.CreateIntrinsicTable(cls, pcc.Game);
                        }
                        else if (!symbols.AddType(cls))
                        {
                            if (isClassOverride)
                            {
                                symbols.TryGetType(cls.Name, out Class existingClass);
                                log.CurrentClass = cls;
                                log.LogError($"A class named '{existingClass.Name}' already exists: #{existingClass.UIndex} in {existingClass.FilePath}");
                                return false;
                            }
                            continue; //class already defined
                        }

                        classes.Add(cls, scriptText);
                    }
                    catch (Exception e)// when (!LegendaryExplorerCoreLib.IsDebug)
                    {
                        log.LogError(e.FlattenException());
                        DisplayError(scriptText, log.ToString());
                        return false;
                    }
                }
                if (classOverride is not null)
                {
                    if (symbols.TryGetType(classOverride.Name, out Class existingClass))
                    {
                        log.CurrentClass = classOverride;
                        log.LogError($"A class named '{existingClass.Name}' already exists: #{existingClass.UIndex} in {existingClass.FilePath}");
                        return false;
                    }
                    classes.Add(classOverride, "");
                }
                if (additionalClasses is not null)
                {
                    foreach (Class additionalClass in additionalClasses)
                    {
                        //should loose classes override?
                        if (!symbols.AddType(additionalClass))
                        {
                            continue; //class already defined
                        }
                        classes.Add(additionalClass, "");
                    }
                }
                LECLog.Debug($"{fileName}: Finished parse.");
                var validator = new ClassValidationVisitor(log, symbols, ValidationPass.ClassRegistration, usop, allowNonUniqueConsts: true);
                foreach (ValidationPass validationPass in Enums.GetValues<ValidationPass>())
                {
                    foreach ((Class cls, string scriptText) in classes)
                    {
                        log.CurrentClass = cls;
                        try
                        {
                            validator.Pass = validationPass;
                            cls.AcceptVisitor(validator);
                            if (log.HasErrors)
                            {
                                DisplayError(scriptText, log.ToString());
                                return false;
                            }
                        }
                        catch (Exception e)// when(!ME3ExplorerCoreLib.IsDebug)
                        {
                            log.LogError(e.FlattenException());
                            DisplayError(scriptText, log.ToString());
                            return false;
                        }
                    }
                    LECLog.Debug($"{fileName}: Finished validation pass {validationPass}.");
                }
                log.CurrentClass = null;
                switch (fileName)
                {
                    case "Engine":
                        symbols.ValidateIntrinsics(usop);
                        break;
                }

#if DEBUGSCRIPT
                //parse function bodies for testing purposes
                foreach ((Class ast, string scriptText) in classes)
                {
                    symbols.RevertToObjectStack();
                    if (!ast.Name.CaseInsensitiveEquals("Object"))
                    {
                        symbols.GoDirectlyToStack(((Class)ast.Parent).GetInheritanceString());
                        symbols.PushScope(ast.Name);
                    }

                    foreach (Function function in ast.Functions.Where(func => !func.IsNative && func.IsDefined))
                    {
                        CodeBodyParser.ParseFunction(function, pcc.Game, scriptText, symbols, log);
                        if (log.Content.Any())
                        {
                            DisplayError(scriptText, log.ToString());
                        }
                    }
                }
#endif

                symbols.RevertToObjectStack();

                return true;
            }
            finally
            {
                Pcc = realPcc;
            }
        }

        private bool _cacheEnabled;
        private readonly Dictionary<int, ObjectBinary> objBinCache = new();
        public string GameRootPath { get; private set; } // Root path that was used to initialize this FileLib. If this is null the default game path was used.

        internal ObjectBinary GetCachedObjectBinary(ExportEntry export, UnrealScriptOptionsPackage usop)
        {
            if (!ReferenceEquals(Pcc, export.FileRef))
            {
                throw new InvalidOperationException("FileLib can only be used with exports from the same file it was created for.");
            }
            // packages without filepaths cannot be uniquely fingerprinted and will not use this this system
            if (_cacheEnabled && export.FileRef.FilePath != null)
            {
                if (!objBinCache.TryGetValue(export.UIndex, out ObjectBinary bin))
                {
                    bin = ObjectBinary.From(export, usop.Cache);
                    objBinCache[export.UIndex] = bin;
                }
                return bin;
            }
            return ObjectBinary.From(export, usop.Cache);
        }

        internal T GetCachedObjectBinary<T>(ExportEntry export, UnrealScriptOptionsPackage usop) where T : ObjectBinary, new()
        {
            if (!ReferenceEquals(Pcc, export.FileRef))
            {
                throw new InvalidOperationException("FileLib can only be used with exports from the same file it was created for.");
            }
            // packages without filepaths cannot be uniquely fingerprinted and will not use this this system
            if (_cacheEnabled && export.FileRef.FilePath != null)
            {
                if (!objBinCache.TryGetValue(export.UIndex, out ObjectBinary bin))
                {
                    bin = ObjectBinary.From(export, usop.Cache);
                    objBinCache[export.UIndex] = bin;
                }
                return (T)bin;
            }
            return ObjectBinary.From<T>(export, usop.Cache);
        }

        [Conditional("DEBUGSCRIPT")]
        private static void DisplayError(string scriptText, string logText)
        {
            string scriptFile = Path.Combine("TEMPME3Script.txt");
            string logFile = Path.Combine("TEMPME3Script.log");
            File.WriteAllText(scriptFile, scriptText);
            File.WriteAllText(logFile, logText);
            Process.Start("notepad++", $"\"{scriptFile}\" \"{logFile}\"");
        }
    }
}
