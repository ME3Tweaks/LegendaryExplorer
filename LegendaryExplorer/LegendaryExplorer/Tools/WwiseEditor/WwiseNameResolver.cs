using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Sound.Wwise;

namespace LegendaryExplorer.Tools.WwiseEditor
{
    /// <summary>
    /// Resolves Wwise FNV-1 32-bit IDs back to human-readable names observed in package files,
    /// bank STID chunks, built-in bus maps, user-assigned labels, or supplemental name lists.
    /// </summary>
    public sealed class WwiseNameResolver
    {
        private readonly Dictionary<uint, HashSet<string>> packageNames = new();
        private readonly Dictionary<uint, HashSet<string>> supplementalNames = new();
        private readonly Dictionary<uint, string> userLabels = new();
        public IReadOnlyDictionary<WwiseHircKey, string> BankLabels { get; set; } = new Dictionary<WwiseHircKey, string>();
        private IReadOnlyDictionary<uint, string> dialogueFxNames = new Dictionary<uint, string>();
        private IReadOnlyDictionary<uint, string> busNames = new Dictionary<uint, string>();

        /// <summary>An independent copy, for adding names off the UI thread while this one stays in use.</summary>
        public WwiseNameResolver Clone()
        {
            var copy = new WwiseNameResolver { busNames = busNames, BankLabels = BankLabels, dialogueFxNames = dialogueFxNames };
            foreach (var (id, names) in packageNames) copy.packageNames[id] = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            foreach (var (id, names) in supplementalNames) copy.supplementalNames[id] = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            foreach (var (id, label) in userLabels) copy.userLabels[id] = label;
            return copy;
        }

        public void SetDialogueFxNames(IReadOnlyDictionary<uint, string> names) => dialogueFxNames = names;

        public void SetBusNames(IReadOnlyDictionary<uint, string> names)
        {
            busNames = names ?? new Dictionary<uint, string>();
        }

        public void SetPackageNames(IEnumerable<string> names)
        {
            packageNames.Clear();
            AddNames(packageNames, names);
        }

        public int AddSupplementalNames(IEnumerable<string> names) => AddNames(supplementalNames, names);

        public void SetUserLabel(uint id, string name)
        {
            if (id == 0) return;
            if (string.IsNullOrWhiteSpace(name))
                userLabels.Remove(id);
            else
                userLabels[id] = name.Trim();
        }

        public bool TryResolve(WwiseHircKey key, out string name) =>
            BankLabels.TryGetValue(key, out name) || TryResolveSharedName(key, out name);

        // Preset names apply across banks in this game. User labels on this export stay local.
        public bool TryResolveSharedName(WwiseHircKey key, out string name) =>
            (key.Namespace == WwiseHircNamespace.FxShareSet && dialogueFxNames.TryGetValue(key.Id, out name)) ||
            TryResolve(key.Id, out name);

        public bool TryResolve(uint id, out string name)
        {
            if (id == 0)
            {
                name = null;
                return false;
            }

            if (userLabels.TryGetValue(id, out string userLabel))
            {
                name = userLabel;
                return true;
            }

            if (busNames.TryGetValue(id, out string busName))
            {
                name = busName;
                return true;
            }

            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddMatches(packageNames, id, matches);
            AddMatches(supplementalNames, id, matches);

            if (matches.Count != 0)
            {
                name = string.Join(" | ", matches.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                return true;
            }

            name = null;
            return false;
        }

        public string FormatId(uint id, WwiseHircNamespace ns) =>
            id == 0 ? "None (0)" : TryResolve(new WwiseHircKey(id, ns), out string label) ? $"{label} ({id})" : id.ToString();

        public string FormatId(uint id, string fallbackPrefix = null)
        {
            if (id == 0) return "None (0)";
            if (TryResolve(id, out string name))
                return $"{name} ({id})";
            return string.IsNullOrEmpty(fallbackPrefix) ? $"{id}" : $"{fallbackPrefix} ({id})";
        }

        public IReadOnlyDictionary<uint, string> BusNames => busNames;

        private static int AddNames(Dictionary<uint, HashSet<string>> destination, IEnumerable<string> names)
        {
            int added = 0;
            foreach (string name in names ?? Enumerable.Empty<string>())
            {
                string trimmedName = name?.Trim();
                if (string.IsNullOrEmpty(trimmedName))
                    continue;

                uint id = WwiseHelper.GetId(trimmedName);
                if (!destination.TryGetValue(id, out HashSet<string> matchingNames))
                {
                    matchingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    destination.Add(id, matchingNames);
                }

                if (matchingNames.Add(trimmedName))
                    added++;
            }
            return added;
        }

        private static void AddMatches(Dictionary<uint, HashSet<string>> source, uint id, HashSet<string> destination)
        {
            if (source.TryGetValue(id, out HashSet<string> names))
                destination.UnionWith(names);
        }
    }
}
