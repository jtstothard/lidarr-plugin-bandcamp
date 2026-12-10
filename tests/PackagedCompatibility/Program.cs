using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

// No plugin/Lidarr project or assembly references: all application types come from inputs.
var runtime = Path.GetFullPath(args[0]);
var pluginPath = Path.GetFullPath(args[1]);
var expected = args.Length > 2 ? args[2] : "healthy";
var context = new RuntimeContext(runtime);
var plugin = context.LoadFromAssemblyPath(pluginPath);
var checkType = plugin.GetType("NzbDrone.Core.Download.Clients.Bandcamp.Session.BandcampSessionHealthCheck", true)!;
var fixture = new SessionFixture(plugin, context);
var scenario = args.Length > 3 ? args[3] : "healthy";
// The fake homepage explicitly reports isLoggedIn=false and a null fanId.
// #46 distinguishes that evidence from an unrecognized/challenged page.
const string signedOutCause = "Bandcamp positively signed the session out; renew in your browser and paste a fresh identity cookie, or configure complete email and password credentials";
const string legacyExpiredCause = "session cookie expired or invalid; paste a fresh identity cookie into the client settings";
// The retained incompatible v1.1.2 control predates typed validation. Require
// its historical message until the modern ABI failure, without accepting that
// obsolete diagnosis from a package exposing the new validation contract.
var expectedCause = plugin.GetType("NzbDrone.Core.Download.Clients.Bandcamp.Session.BandcampValidationOutcome") != null
    ? signedOutCause : legacyExpiredCause;
if (scenario == "retag")
{
    // Canonical retag of a real FLAC through this runtime's AudioTag/TagLib, read back via
    // Lidarr's own AudioTag -> ParsedTrackInfo conversion (each version's ID semantics).
    if (expected != "behavior")
        throw new ArgumentException("The retag scenario only runs as behavior");
    var retag = RetagProbe.Run(plugin, context);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        processId = Environment.ProcessId,
        hostRuntime = Environment.Version.ToString(),
        scenario,
        diagnosticPassed = false,
        behavioralPassed = retag.Passed,
        observed = retag.Observed,
        exception = retag.Error?.GetType().FullName,
        message = retag.Error?.Message,
        assemblies = LoadedAssemblies()
    }, new JsonSerializerOptions { WriteIndented = true }));
    return retag.Passed ? 0 : 1;
}
if (scenario == "email")
{
    // #75: the merged mail libraries stay internal, Lidarr's container and schema builder accept the
    // email indexer, and one synthetic email becomes one release through a read-only IMAP session.
    if (expected != "behavior")
        throw new ArgumentException("The email scenario only runs as behavior");
    var email = EmailProbe.Run(plugin, context);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        processId = Environment.ProcessId,
        hostRuntime = Environment.Version.ToString(),
        scenario,
        diagnosticPassed = false,
        behavioralPassed = email.Passed,
        observed = email.Observed,
        exception = email.Error?.GetType().FullName,
        message = email.Error?.Message,
        assemblies = LoadedAssemblies()
    }, new JsonSerializerOptions { WriteIndented = true }));
    return email.Passed ? 0 : 1;
}
object? provider = null;
if (scenario is "healthy" or "warning" or "restored" or "disabled" or "multiple")
{
    provider = fixture.AddClient(7, "My Bandcamp", scenario != "disabled");
    await fixture.ValidateAsync(provider, scenario == "healthy");
    if (scenario == "disabled")
        await fixture.ValidateAsync(fixture.AddClient(8, "Healthy Bandcamp"), true);
    if (scenario == "multiple")
        await fixture.ValidateAsync(fixture.AddClient(8, "Other Bandcamp"), false);
}
else throw new ArgumentException("Unknown scenario: " + scenario);
var check = fixture.CreateCheck(checkType);
Exception? failure = null;
object? result = null;
bool? warningBeforeRestore = null;
try
{
    if (scenario == "restored")
    {
        // The same Check instance must warn before validation, then return OK after it.
        if (expected == "behavior")
            warningBeforeRestore = IsWarning(checkType.GetMethod("Check")!.Invoke(check, null), false);
        await fixture.ValidateAsync(provider!, true);
    }
    result = checkType.GetMethod("Check")!.Invoke(check, null);
}
catch (TargetInvocationException e) { failure = e.InnerException; }

string? Property(object? value, string name) => value?.GetType().GetProperty(name)?.GetValue(value)?.ToString();
bool IsWarning(object? value, bool multiple)
{
    var message = Property(value, "Message");
    return Property(value, "Type") == "Warning" &&
        message?.Contains("My Bandcamp: " + expectedCause) == true &&
        (!multiple || message.Contains("Other Bandcamp: " + expectedCause)) &&
        (value?.GetType().GetProperty("Reason") == null || Property(value, "Reason") == "DownloadClientStatusSingleClient");
}
var severity = Property(result, "Type");
var healthMessage = Property(result, "Message");
var reason = Property(result, "Reason");
// An expected diagnostic is distinct from a passing health behavior.
const string removedConstructor = "Method not found: 'Void NzbDrone.Core.HealthCheck.HealthCheck..ctor(System.Type, NzbDrone.Core.HealthCheck.HealthCheckResult, System.String, System.String)'.";
var passed = expected switch
{
    "known-bad" => failure is MissingMethodException && failure.Message == removedConstructor,
    "healthy" => failure == null && severity == "Ok",
    "behavior" => failure == null && (scenario switch
    {
        "warning" => IsWarning(result, false),
        "multiple" => IsWarning(result, true),
        "restored" => warningBeforeRestore == true && severity == "Ok" && string.IsNullOrEmpty(healthMessage),
        _ => severity == "Ok" && string.IsNullOrEmpty(healthMessage)
    }),
    _ => throw new ArgumentException("Expected behavior, healthy or known-bad")
};
var assemblies = LoadedAssemblies();
Console.WriteLine(JsonSerializer.Serialize(new
{
    processId = Environment.ProcessId,
    hostRuntime = Environment.Version.ToString(),
    scenario,
    homepageCalls = fixture.HomepageCalls,
    diagnosticPassed = expected == "known-bad" && passed,
    behavioralPassed = expected != "known-bad" && passed,
    warningBeforeRestore,
    severity,
    healthMessage,
    reason,
    exception = failure?.GetType().FullName,
    message = failure?.Message,
    assemblies
}, new JsonSerializerOptions { WriteIndented = true }));
return passed ? 0 : 1;

object[] LoadedAssemblies()
{
    var loaded = context.Assemblies.Select(a => new
    {
        name = a.GetName().Name,
        identity = a.FullName,
        path = a.Location,
        sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(a.Location)))
    }).OrderBy(a => a.name).ToArray();
    if (!loaded.Any(a => a.name == "Lidarr.Core") ||
        loaded.Where(a => a.name != plugin.GetName().Name).Any(a => Path.GetDirectoryName(a.path) != runtime))
        throw new Exception("Application dependency escaped the selected runtime");
    return loaded.Cast<object>().ToArray();
}

static class RetagProbe
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.Instance;

    private static readonly Dictionary<string, string> Expected = new()
    {
        ["AlbumTitle"] = "Probe Album",
        ["Title"] = "Probe Track",
        ["ArtistTitle"] = "Probe Artist",
        ["ReleaseMBId"] = "release-mbid",
        ["RecordingMBId"] = "recording-mbid",
        ["TrackMBId"] = "release-track-mbid"
    };

    public static (bool Passed, Dictionary<string, string?> Observed, Exception? Error) Run(Assembly plugin, AssemblyLoadContext context)
    {
        var directory = Path.Combine(Path.GetTempPath(), "bandcamp-retag-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "01 - fixture.flac");
        var observed = new Dictionary<string, string?>();
        Directory.CreateDirectory(directory);
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "silence.flac"), path);
            var retagContext = New(plugin, "BandcampRetagContext", new()
            {
                ["ArtistName"] = "Probe Artist",
                ["AlbumTitle"] = "Probe Album",
                ["AlbumMusicBrainzId"] = "release-group-mbid",
                ["PreferredRelease"] = New(plugin, "BandcampRetagReleaseContext", new()
                {
                    ["ReleaseMusicBrainzId"] = "release-mbid",
                    ["DiscCount"] = 1
                })
            });
            var tracks = (System.Collections.IList)retagContext.GetType().GetProperty("Tracks", Instance)!.GetValue(retagContext)!;
            tracks.Add(New(plugin, "BandcampRetagTrackContext", new()
            {
                ["AbsoluteTrackNumber"] = 1,
                ["MediumNumber"] = 1,
                ["Title"] = "Probe Track",
                ["RecordingMusicBrainzId"] = "recording-mbid",
                ["ReleaseTrackMusicBrainzId"] = "release-track-mbid"
            }));

            var apply = plugin.GetType("NzbDrone.Core.Download.Clients.Bandcamp.BandcampDownloadProxy", true)!
                .GetMethod("ApplyCanonicalTagsToFile", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            // Older packages return void; a false return means track IDs were skipped.
            var wrote = apply.Invoke(null, new object?[] { path, retagContext, 0, 1, null }) is not bool written || written;

            var core = context.LoadFromAssemblyName(new AssemblyName("Lidarr.Core"));
            var audioTag = core.GetType("NzbDrone.Core.MediaFiles.AudioTag", true)!;
            var tag = Activator.CreateInstance(audioTag, path)!;
            var parsed = audioTag.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == "op_Implicit" && m.ReturnType.Name == "ParsedTrackInfo")
                .Invoke(null, new[] { tag })!;
            foreach (var name in Expected.Keys)
                observed[name] = parsed.GetType().GetProperty(name, Instance)?.GetValue(parsed)?.ToString();
            observed["trackIdsWritten"] = wrote.ToString();
            return (wrote && Expected.All(e => observed[e.Key] == e.Value), observed, null);
        }
        catch (TargetInvocationException e)
        {
            return (false, observed, e.InnerException);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static object New(Assembly plugin, string name, Dictionary<string, object> values)
    {
        var type = plugin.GetType("NzbDrone.Core.Download.Clients.Bandcamp." + name, true)!;
        var instance = Activator.CreateInstance(type, nonPublic: true)!;
        foreach (var (property, value) in values)
            type.GetProperty(property, Instance)!.SetValue(instance, value);
        return instance;
    }
}

sealed class RuntimeContext(string runtime) : AssemblyLoadContext("selected-runtime", isCollectible: false)
{
    protected override Assembly? Load(AssemblyName name)
    {
        // Use this process's framework, not cross-platform ReadyToRun framework files in the archive.
        var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        if (framework.Any(p => Path.GetFileNameWithoutExtension(p) == name.Name &&
            Path.GetDirectoryName(p) == Path.GetDirectoryName(typeof(object).Assembly.Location))) return null;
        var path = Path.Combine(runtime, name.Name + ".dll");
        if (File.Exists(path)) return LoadFromAssemblyPath(path);
        throw new FileNotFoundException("Selected runtime dependency missing: " + name, path);
    }
}

// Inert external boundary for IDownloadClientFactory (empty clients) and localization.
// No HTTP, credentials, download worker, service host, database or production config.
public class EmptyBoundary : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }
    public static object Create(Type type, Func<MethodInfo, object?[]?, object?>? handler = null)
    {
        var proxy = (EmptyBoundary)Create(type, typeof(EmptyBoundary));
        proxy.Handler = handler;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (Handler != null) return Handler(method!, args);
        var type = method!.ReturnType;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            return Activator.CreateInstance(type);
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
