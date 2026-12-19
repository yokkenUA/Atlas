namespace Atlas
{
    using GameHelper;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections;
    using System.IO;
    using System.Reflection;

    public sealed partial class Atlas
    {
        private const string ConqPluginName = "Conquerors";

        private bool conqPluginEnabled = true;   // unknown counts as enabled (planner off)
        private string conqDetectSource = "none";
        private DateTime conqNextDetect = DateTime.MinValue;
        private DateTime conqNextFileRead = DateTime.MinValue;
        private bool conqFileEnabled = true;
        private string conqFileSource = "none";
        private bool conqDetectWarned;
        private FieldInfo conqPluginsField;
        private PropertyInfo conqNameProp, conqMetaProp, conqEnableProp;
        private bool conqReflectionBroken;

        // The Conquerors plugin owns the same battle UI; while it is enabled the Atlas planner stays off.
        // Re-evaluated every second: reflection on the host's plugin list, else configs/plugins.json.
        private bool ConqPluginIsEnabled()
        {
            var now = DateTime.UtcNow;
            if (now < conqNextDetect)
                return conqPluginEnabled;
            conqNextDetect = now.AddSeconds(1);

            bool found, enabled;
            if (!conqReflectionBroken && TryDetectByReflection(out found, out enabled))
            {
                conqPluginEnabled = found && enabled;
                conqDetectSource = "reflection";
                return conqPluginEnabled;
            }
            conqReflectionBroken = true;

            if (TryDetectByFile(now, out enabled))
            {
                conqPluginEnabled = enabled;
                conqDetectSource = "file";
                return conqPluginEnabled;
            }

            conqPluginEnabled = true;
            conqDetectSource = "none";
            if (!conqDetectWarned)
            {
                conqDetectWarned = true;
                this.Logger.Warning("Could not determine whether the Conquerors plugin is enabled; the Atlas battle planner stays off.");
            }
            return true;
        }

        // PManager.Plugins is an internal static list of internal records (Name, Metadata.Enable); only
        // FieldInfo/PropertyInfo are cached and no container is kept after the enumeration.
        private bool TryDetectByReflection(out bool found, out bool enabled)
        {
            found = enabled = false;
            try
            {
                if (conqPluginsField == null)
                {
                    var t = typeof(Core).Assembly.GetType("GameHelper.Plugin.PManager");
                    conqPluginsField = t?.GetField("Plugins", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                    if (conqPluginsField == null)
                        return false;
                }
                if (conqPluginsField.GetValue(null) is not IEnumerable list)
                    return false;
                lock (list)
                {
                    foreach (var item in list)
                    {
                        if (item == null)
                            continue;
                        conqNameProp ??= item.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
                        conqMetaProp ??= item.GetType().GetProperty("Metadata", BindingFlags.Public | BindingFlags.Instance);
                        if (conqNameProp == null || conqMetaProp == null)
                            return false;
                        if (!string.Equals(conqNameProp.GetValue(item) as string, ConqPluginName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var meta = conqMetaProp.GetValue(item);
                        if (meta == null)
                            return false;
                        conqEnableProp ??= meta.GetType().GetProperty("Enable", BindingFlags.Public | BindingFlags.Instance);
                        if (conqEnableProp == null || conqEnableProp.GetValue(meta) is not bool en)
                            return false;
                        found = true;
                        enabled = en;
                        return true;
                    }
                }
                return true;   // list read fine, Conquerors not installed
            }
            catch
            {
                return false;
            }
        }

        // configs/plugins.json {name:{Enable:bool}} plus the Plugins/Conquerors directory; read at most every 5 s.
        private bool TryDetectByFile(DateTime now, out bool enabled)
        {
            enabled = conqFileEnabled;
            if (now < conqNextFileRead)
                return conqFileSource == "ok";
            conqNextFileRead = now.AddSeconds(5);
            conqFileSource = "none";
            try
            {
                var dir = Path.Join(Path.GetDirectoryName(DllDirectory.TrimEnd('\\', '/')), ConqPluginName);
                bool result = false;
                if (Directory.Exists(dir))
                {
                    var file = GameHelper.Settings.State.PluginsMetadataFile.FullName;
                    var root = JObject.Parse(File.ReadAllText(file));
                    result = true;   // no entry = default Enable (true)
                    foreach (var p in root.Properties())
                        if (string.Equals(p.Name, ConqPluginName, StringComparison.OrdinalIgnoreCase))
                            result = p.Value?["Enable"]?.Value<bool>() ?? true;
                }
                conqFileEnabled = result;
                conqFileSource = "ok";
                enabled = result;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
