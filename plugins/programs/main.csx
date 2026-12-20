using Microsoft.Win32;
using System.Text.Json;

class ProgramEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Target { get; set; }
    public string? Arguments { get; set; }
}

var refreshLock = new object();
Task<List<ProgramEntry>>? refresh = null;
List<ProgramEntry>? cache = null;
var refreshAfter = DateTime.MinValue;
IPluginContext? context = null;

// PowerShell provides the Windows Shell and Search COM objects in an STA.
const string CatalogScript = """
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    $apps = [Collections.Generic.List[object]]::new()
    $wsh = New-Object -ComObject WScript.Shell
    foreach ($folder in 'StartMenu', 'CommonStartMenu', 'Programs', 'CommonPrograms') {
        $root = [Environment]::GetFolderPath($folder)
        if (!$root) { continue }
        foreach ($link in Get-ChildItem -LiteralPath $root -Filter *.lnk -File -Recurse -ErrorAction SilentlyContinue) {
            $shortcut = $null
            try { $shortcut = $wsh.CreateShortcut($link.FullName) } catch {}
            $apps.Add(@{ Name = $link.BaseName; Path = $link.FullName; Target = $shortcut.TargetPath; Arguments = $shortcut.Arguments })
        }
    }
    try {
        $shell = New-Object -ComObject Shell.Application
        foreach ($app in $shell.NameSpace('shell:AppsFolder').Items()) {
            $path = $app.Path
            if ($path -like '*.exe' -and [IO.Path]::IsPathRooted($path)) {
                $apps.Add(@{ Name = $app.Name; Path = $path })
            } elseif ($path -and !$path.Contains('\') -and !$path.Contains(':')) {
                $apps.Add(@{ Name = $app.Name; Path = "shell:AppsFolder\$path" })
            }
        }
    } catch {}
    ConvertTo-Json -InputObject $apps.ToArray() -Compress
    """;

const string SearchScript = """
    $ErrorActionPreference = 'Stop'
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    $connection = New-Object -ComObject ADODB.Connection
    try {
        $connection.Open("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';")
        $rows = $connection.Execute("SELECT System.ItemPathDisplay FROM SYSTEMINDEX WHERE System.FileExtension = '.exe'")
        while (!$rows.EOF) {
            $path = $rows.Fields.Item(0).Value
            if ($path -is [string]) { [Console]::WriteLine($path) }
            $rows.MoveNext()
        }
        $rows.Close()
    } finally {
        if ($connection.State) { $connection.Close() }
    }
    """;

async Task<string> ReadWindowsSource(string script)
{
    var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
        "WindowsPowerShell", "v1.0", "powershell.exe"))
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-STA", "-Command", script })
        start.ArgumentList.Add(arg);

    using var process = Process.Start(start);
    if (process is null) return "";

    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        await Task.WhenAll(output, error).ConfigureAwait(false);
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException((await error.ConfigureAwait(false)).Split('\n')[0].Trim());
        return await output.ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        return "";
    }
}

async Task<List<ProgramEntry>> ReadShellApps()
{
    try
    {
        var output = await ReadWindowsSource(CatalogScript).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(output)
            ? [] : JsonSerializer.Deserialize<List<ProgramEntry>>(output) ?? [];
    }
    catch (Exception ex)
    {
        context?.Log.Warn($"Could not read the Windows app catalog: {ex.Message}");
        return [];
    }
}

async Task<string[]> ReadIndexedExecutables()
{
    try
    {
        var output = await ReadWindowsSource(SearchScript).ConfigureAwait(false);
        return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }
    catch (Exception ex)
    {
        context?.Log.Warn($"Could not read the Windows Search index: {ex.Message}");
        return [];
    }
}

IEnumerable<ProgramEntry> ReadAppPaths()
{
    const string key = @"Software\Microsoft\Windows\CurrentVersion\App Paths";

    foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
    foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
    {
        using var registry = RegistryKey.OpenBaseKey(hive, view);
        using var paths = registry.OpenSubKey(key);
        if (paths is null) continue;

        foreach (var name in paths.GetSubKeyNames())
        {
            using var app = paths.OpenSubKey(name);
            if (app?.GetValue(null) is not string value) continue;
            var path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
            if (Path.IsPathFullyQualified(path) && File.Exists(path))
                yield return new ProgramEntry { Name = Path.GetFileNameWithoutExtension(name), Path = path };
        }
    }
}

IEnumerable<string> ReadPortableExecutables()
{
    // The Downloads shell folder can be redirected, like Desktop.
    using var folders = Registry.CurrentUser.OpenSubKey(
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
    var downloads = folders?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    var roots = new List<string> { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), downloads };
    var settings = Path.Combine(context!.DataDirectory, "portable-folders.txt");
    try
    {
        if (File.Exists(settings)) roots.AddRange(File.ReadAllLines(settings));
    }
    catch (IOException ex) { context.Log.Warn(ex.Message); }
    catch (UnauthorizedAccessException ex) { context.Log.Warn(ex.Message); }

    var options = new EnumerationOptions
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden
    };

    foreach (var root in roots.Select(r => Environment.ExpandEnvironmentVariables(r.Trim()))
                              .Distinct(StringComparer.OrdinalIgnoreCase))
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) continue;

        // Materialize per root so a directory removed during enumeration cannot abort the refresh.
        string[] files;
        try { files = Directory.GetFiles(root, "*.exe", options); }
        catch (IOException) { continue; }
        catch (UnauthorizedAccessException) { continue; }

        foreach (var file in files) yield return file;
    }
}

async Task<List<ProgramEntry>> LoadPrograms()
{
    var shell = ReadShellApps();
    var indexed = ReadIndexedExecutables();
    var found = new Dictionary<string, ProgramEntry>(StringComparer.OrdinalIgnoreCase);
    var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var shortcutNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var shortcuts = new HashSet<(string Name, string Target, string Arguments)>();

    void Add(ProgramEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Path)
            || entry.Name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) return;

        // Packaged apps launch through AppsFolder, including those also registered in App Paths.
        if (entry.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && entry.Path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return;

        if (entry.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(entry.Target))
            {
                if (!shortcuts.Add((entry.Name.ToUpperInvariant(), entry.Target.ToUpperInvariant(), entry.Arguments ?? "")))
                    return;
                targets.Add(entry.Target);
            }
            shortcutNames.Add(entry.Name);
        }
        else if (targets.Contains(entry.Path) ||
                 (entry.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) && shortcutNames.Contains(entry.Name)))
            return;

        found.TryAdd(entry.Path, entry);
    }

    foreach (var entry in await shell.ConfigureAwait(false)) Add(entry);
    foreach (var entry in ReadAppPaths()) Add(entry);
    foreach (var path in ReadPortableExecutables().Concat(await indexed.ConfigureAwait(false)))
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
        Add(new ProgramEntry { Name = Path.GetFileNameWithoutExtension(path), Path = path });
    }
    return found.Values.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
}

async Task<List<ProgramEntry>> RefreshPrograms()
{
    try
    {
        var programs = await LoadPrograms().ConfigureAwait(false);
        lock (refreshLock) cache = programs;
        return programs;
    }
    catch (Exception ex)
    {
        context?.Log.Warn($"Could not refresh Programs: {ex.Message}");
        lock (refreshLock) return cache ?? [];
    }
    finally
    {
        lock (refreshLock) refreshAfter = DateTime.UtcNow.AddMinutes(1);
    }
}

Task<List<ProgramEntry>> StartRefresh()
{
    lock (refreshLock)
    {
        if (refresh is null || (refresh.IsCompleted && DateTime.UtcNow >= refreshAfter))
            refresh = Task.Run(RefreshPrograms);
        return refresh;
    }
}

int ScoreOf(string name, string term)
{
    if (name.Equals(term, StringComparison.CurrentCultureIgnoreCase)) return 100;
    if (name.StartsWith(term, StringComparison.CurrentCultureIgnoreCase)) return 75;
    if (name.Contains(term, StringComparison.CurrentCultureIgnoreCase)) return 45;

    var initials = string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w[0]));
    return initials.StartsWith(term, StringComparison.CurrentCultureIgnoreCase) ? 55 : -1;
}

int ScoreEntry(ProgramEntry entry, string term)
{
    var score = ScoreOf(entry.Name, term);
    var executable = entry.Target ?? entry.Path;
    return executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        ? Math.Max(score, ScoreOf(Path.GetFileNameWithoutExtension(executable), term))
        : score;
}

void Launch(string path, bool runAsAdmin)
{
    if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
    {
        Process.Start("explorer.exe", path);
        return;
    }

    Process.Start(new ProcessStartInfo(path)
    {
        UseShellExecute = true,
        Verb = runAsAdmin ? "runas" : "",
        WorkingDirectory = path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(path) ?? "" : ""
    });
}

return Plugin.Create(async (query, cancellationToken) =>
{
    var term = query.Search.Trim();
    if (term.Length < 2) return [];

    var pending = StartRefresh();
    List<ProgramEntry>? programs;
    lock (refreshLock) programs = cache;
    programs ??= await pending.WaitAsync(cancellationToken).ConfigureAwait(false);

    return programs
        .Select(entry => new { Entry = entry, Score = ScoreEntry(entry, term) })
        .Where(result => result.Score >= 0)
        .Where(result => !result.Entry.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                         File.Exists(result.Entry.Path))
        .OrderByDescending(result => result.Score)
        .ThenByDescending(result => result.Entry.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        .Take(15)
        .Select(result => new PluginResult
        {
            Id = result.Entry.Path,
            Title = result.Entry.Name,
            Subtitle = result.Entry.Path,
            IconPath = result.Entry.Path,
            Score = result.Score,
            Action = () => Launch(result.Entry.Path, false),
            AdminAction = result.Entry.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                ? null : () => Launch(result.Entry.Path, true)
        })
        .ToList();
}, (pluginContext, cancellationToken) =>
{
    context = pluginContext;
    _ = StartRefresh();
    return Task.CompletedTask;
});
