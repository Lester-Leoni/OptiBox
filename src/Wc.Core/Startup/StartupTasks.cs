using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;

namespace Wc.Core.Startup;

// Local Task Scheduler only. Never runs a task, resolves its executable, reads
// action arguments into the report or follows paths embedded in a task.
internal static class StartupTasks
{
    private const int IncludeHidden = 1;
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const int MaxXml = 512 * 1024;

    internal static void Read(StartupInventory.Reader r)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        object service = Activator.CreateInstance(type)!;
        try
        {
            ((dynamic)service).Connect(); // no server, credentials or impersonation
            var pending = new Queue<string>();
            pending.Enqueue(@"\");
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int tasks = 0;
            while (pending.TryDequeue(out string? name))
            {
                r.Check();
                if (!visited.Add(name)) continue;
                r.TryRead(() =>
                {
                    object folder = ((dynamic)service).GetFolder(name);
                    try
                    {
                        r.TryRead(() => Each((object)((dynamic)folder).GetTasks(IncludeHidden), r, task =>
                        {
                            if (++tasks > 8192) { r.Skip(); return; }
                            dynamic item = task;
                            string path = (string)item.Path;
                            string xml = (string)item.Xml;
                            int state = 0;
                            r.TryRead(() => state = (int)item.State);
                            foreach (var row in Parse(path, xml, state)) r.Add(row);
                        }));
                        r.TryRead(() => Each((object)((dynamic)folder).GetFolders(0), r, sub =>
                        {
                            if (visited.Count + pending.Count >= 1024) { r.Skip(); return; }
                            pending.Enqueue((string)((dynamic)sub).Path);
                        }));
                    }
                    finally { Release(folder); }
                });
                if (tasks > 8192) break;
            }
        }
        finally { Release(service); }
    }

    private static void Each(object collection, StartupInventory.Reader r, Action<object> visit)
    {
        try
        {
            int count = (int)((dynamic)collection).Count;
            if (count > 8192) { count = 8192; r.Skip(); }
            for (int i = 1; i <= count; ++i)
                r.TryRead(() =>
                {
                    // Both folder and task collections expose a one-based Item property.
                    object entry = ((dynamic)collection)[i];
                    try { visit(entry); }
                    finally { Release(entry); }
                });
        }
        finally { Release(collection); }
    }

    private static void Release(object value)
    {
        if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    internal static IEnumerable<StartupItem> Parse(string path, string xml, int state)
    {
        if (xml.Length > MaxXml || string.IsNullOrEmpty(path)) throw new InvalidDataException();
        using var text = new StringReader(xml);
        using var input = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = MaxXml, IgnoreComments = true
        });
        var task = XElement.Load(input);
        if (task.Name != Ns + "Task") throw new InvalidDataException();
        var triggers = task.Element(Ns + "Triggers");
        if (triggers is null) yield break;
        var settings = task.Element(Ns + "Settings");
        bool enabled = (bool?)settings?.Element(Ns + "Enabled") ?? true;
        bool hidden = (bool?)settings?.Element(Ns + "Hidden") ?? false;
        // Only a single Exec has an unambiguous image. Never read Arguments or try
        // to load a referenced binary. A mixed-action task still has a source path.
        var actions = task.Element(Ns + "Actions")?.Elements().Take(2).ToArray() ?? [];
        var image = actions.Length == 1 && actions[0].Name == Ns + "Exec"
            ? StartupInventory.ImageOnly((string?)actions[0].Element(Ns + "Command")) : null;
        var observed = state switch
        {
            4 => StartupObserved.Running, 3 => StartupObserved.Ready, 2 => StartupObserved.Queued,
            _ => StartupObserved.Unknown
        };
        foreach (var trigger in triggers.Elements())
        {
            bool boot = trigger.Name == Ns + "BootTrigger";
            if (!boot && trigger.Name != Ns + "LogonTrigger") continue;
            bool triggerEnabled = (bool?)trigger.Element(Ns + "Enabled") ?? true;
            var setting = !enabled || !triggerEnabled ? StartupSetting.Disabled :
                state == 1 ? StartupSetting.Unknown : StartupSetting.Enabled;
            // A user-specific logon trigger isn't necessarily the current user.
            var scope = boot ? StartupReach.Machine :
                string.IsNullOrWhiteSpace((string?)trigger.Element(Ns + "UserId"))
                ? StartupReach.Unspecified : StartupReach.SpecificAccount;
            yield return new(StartupOrigin.Scheduler, path[(path.LastIndexOf('\\') + 1)..],
                path, image, boot ? StartupWhen.Boot : StartupWhen.Logon, scope, setting, observed, hidden);
        }
    }
}
