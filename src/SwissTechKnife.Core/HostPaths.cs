using System;
using System.IO;

namespace SwissTechKnife.Core
{
    /// <summary>Per-user folders. Everything lives under %LOCALAPPDATA%\SwissTechKnife.</summary>
    public sealed class HostPaths
    {
        public HostPaths(string root)
        {
            Root = root;
            Modules = Path.Combine(root, "modules");
            Data = Path.Combine(root, "data");
            Logs = Path.Combine(root, "logs");
            Cache = Path.Combine(root, "cache");
            Downloads = Path.Combine(root, "downloads");
            Jit = Path.Combine(root, "jit");
            StateFile = Path.Combine(root, "state.json");
            SettingsFile = Path.Combine(root, "settings.json");
            CatalogCacheFile = Path.Combine(Cache, "catalog.json");
            StartGuardFile = Path.Combine(root, "start-guard.txt");
        }

        /// <summary>%LOCALAPPDATA%\SwissTechKnife, or STK_HOME (isolated profile for development and tests).</summary>
        public static HostPaths Default { get; } = new HostPaths(
            Environment.GetEnvironmentVariable("STK_HOME") is string home && home.Length > 0
                ? Path.GetFullPath(home)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwissTechKnife"));

        public string Root { get; }
        public string Modules { get; }
        public string Data { get; }
        public string Logs { get; }
        public string Cache { get; }
        public string Downloads { get; }
        public string Jit { get; }
        public string StateFile { get; }
        public string SettingsFile { get; }
        public string CatalogCacheFile { get; }
        public string StartGuardFile { get; }

        public string ModuleRoot(string id) => Path.Combine(Modules, ModuleId.Validate(id));

        public string ModuleData(string id) => Path.Combine(Data, ModuleId.Validate(id));

        /// <summary>
        /// True for a folder below modules/ that is reached without going through a link. Paths read from state.json
        /// must pass before anything is loaded from them or deleted.
        /// </summary>
        public bool IsModuleFolder(string directory)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory))
                {
                    return false;
                }
                string root = Path.GetFullPath(Modules).TrimEnd('\\') + "\\";
                string full = Path.GetFullPath(directory).TrimEnd('\\');
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                string current = root;
                foreach (string segment in full.Substring(root.Length).Split('\\'))
                {
                    current = Path.Combine(current, segment);
                    if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>A plain file or folder name: no path, no "..", nothing Windows would turn into another name.</summary>
        public static bool IsPlainName(string name) =>
            !string.IsNullOrWhiteSpace(name)
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && !name.EndsWith(".", StringComparison.Ordinal)
            && !name.EndsWith(" ", StringComparison.Ordinal);

        public void EnsureCreated()
        {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Modules);
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Logs);
            Directory.CreateDirectory(Cache);
            Directory.CreateDirectory(Downloads);
            Directory.CreateDirectory(Jit);
        }
    }

    public static class ModuleId
    {
        /// <summary>Ids are used as folder names: lowercase letters, digits and dashes only (no path tricks).</summary>
        public static bool IsValid(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length < 2 || id.Length > 64)
            {
                return false;
            }
            if (!IsLowerAlnum(id[0]))
            {
                return false;
            }
            foreach (char c in id)
            {
                if (!IsLowerAlnum(c) && c != '-')
                {
                    return false;
                }
            }
            return true;
        }

        public static string Validate(string id)
        {
            if (!IsValid(id))
            {
                throw new ArgumentException("Invalid module id: " + (id ?? "<null>"));
            }
            return id;
        }

        private static bool IsLowerAlnum(char c) => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
    }
}
