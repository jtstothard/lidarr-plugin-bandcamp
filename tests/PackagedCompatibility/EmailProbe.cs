using System.Collections;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Runtime.Loader;

// #75 email indexer scenario, run against each pinned runtime with the packaged (merged) DLL:
//  - MailKit, MimeKit and BouncyCastle are merged and internalized: no exported type or assembly
//    reference leaks, Lidarr's DryIoc scan registers no service from them, and none of the
//    runtime's own copies get loaded;
//  - the settings build a schema through Lidarr's own SchemaBuilder and read back from it;
//  - the indexer is built from the runtime's types, its Test() logs in read-only, and FetchRecent()
//    turns one synthetic email on a loopback TLS IMAP server into one release, reading the
//    (fake) download page once, while the mailbox sees only EXAMINE and BODY.PEEK;
//  - Lidarr's container registers BandcampBlocklist as an IBlocklistForProtocol, injects it into the
//    runtime's own BlocklistService, and that service then blocklists a failed emailed claim and
//    rejects the same release on the next sync (without it, Lidarr never blocklists the protocol),
//    while a failed purchase is still offered again, as before the email indexer existed.
// No network beyond loopback, no credentials, no Bandcamp requests.
static class EmailProbe
{
    private const string Indexers = "NzbDrone.Core.Indexers.BandcampEmail.";
    private const string Link = "https://bandcamp.com/download?from=email&id=1000000001&payment_id=2000000001&sig=0123456789abcdef0123456789abcdef&type=album";
    private static readonly string[] Merged = { "MailKit", "MimeKit", "BouncyCastle.Cryptography" };
    private static readonly string[] MergedNamespaces = { "MailKit", "MimeKit", "Org.BouncyCastle" };
    private static readonly string[] Mutating = { "SELECT", "STORE", "UID STORE", "COPY", "UID COPY", "MOVE", "UID MOVE", "EXPUNGE", "UID EXPUNGE", "CLOSE", "UNSELECT", "APPEND", "DELETE" };

    public static (bool Passed, Dictionary<string, string?> Observed, Exception? Error) Run(Assembly plugin, AssemblyLoadContext context)
    {
        var observed = new Dictionary<string, string?>();
        try
        {
            var checks = new List<bool>();
            var core = context.LoadFromAssemblyName(new AssemblyName("Lidarr.Core"));
            var common = context.LoadFromAssemblyName(new AssemblyName("Lidarr.Common"));
            var nlog = context.LoadFromAssemblyName(new AssemblyName("NLog"));
            var logger = nlog.GetType("NLog.LogManager", true)!.GetMethod("GetLogger", new[] { typeof(string) })!
                .Invoke(null, new object[] { "PackagedCompatibility" })!;

            // 1. Internalized dependencies.
            var leakedTypes = plugin.GetExportedTypes().Count(t => MergedNamespaces.Any(n => t.Namespace?.StartsWith(n, StringComparison.Ordinal) == true));
            var leakedReferences = plugin.GetReferencedAssemblies().Count(a => Merged.Contains(a.Name));
            var mergedPresent = plugin.GetType("MailKit.Net.Imap.ImapClient") is { IsPublic: false };
            observed["exportedMergedTypes"] = leakedTypes.ToString();
            observed["mergedAssemblyReferences"] = leakedReferences.ToString();
            observed["mailKitMergedInternal"] = mergedPresent.ToString();
            checks.Add(leakedTypes == 0 && leakedReferences == 0 && mergedPresent);

            // 2. Lidarr's own container scan of the plugin assembly (Bootstrap → AutoAddServices).
            var registrations = ContainerScan(plugin, core, common, context, observed);
            checks.Add(registrations);

            // 3. Settings through Lidarr's SchemaBuilder.
            var settingsType = plugin.GetType(Indexers + "BandcampEmailIndexerSettings", true)!;
            var settings = Activator.CreateInstance(settingsType)!;
            var defaultsInvalid = !IsValid(settingsType.GetMethod("Validate")!.Invoke(settings, null)!);
            checks.Add(defaultsInvalid && Schema(settings, context, observed));

            // 4. Indexer end to end against a loopback IMAP server and a fake download page.
            using var server = new FakeImapServer();
            server.Inbox.Add(FakeImapMessage.BandcampDownload(41, DateTime.UtcNow.AddDays(-1), "Probe Label", "Probe Album",
                Link.Replace("https://", "http://")));
            Set(settings, "Host", "localhost");
            Set(settings, "Port", server.Port);
            Set(settings, "Username", FakeImapServer.User);
            Set(settings, "Password", FakeImapServer.Pass);
            checks.Add(IsValid(settingsType.GetMethod("Validate")!.Invoke(settings, null)!));

            var pageReads = 0;
            var http = EmptyBoundary.Create(common.GetType("NzbDrone.Common.Http.IHttpClient", true)!, (method, args) =>
            {
                if (method.Name != "ExecuteAsync" || args?.Length != 1)
                    throw new InvalidOperationException("Unexpected HTTP boundary call: " + method);
                var request = args[0]!;
                var url = request.GetType().GetProperty("Url")!.GetValue(request)!.ToString();
                if (url != Link)
                    throw new InvalidOperationException("Only the fake emailed download page is supported");
                var headers = request.GetType().GetProperty("Headers")!.GetValue(request)!;
                if (headers.GetType().GetMethod("GetValues", new[] { typeof(string) })!.Invoke(headers, new object[] { "Cookie" }) != null)
                    throw new InvalidOperationException("The download page read must be anonymous");
                pageReads++;
                return Response(common, request, DownloadPage());
            });
            var wrapperType = plugin.GetType("NzbDrone.Core.Http.Bandcamp.BandcampHttpClient", true)!;
            var wrapper = wrapperType.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
                new[] { common.GetType("NzbDrone.Common.Http.IHttpClient", true)!, logger.GetType() }, null)!.Invoke(new[] { http, logger });
            var api = Activator.CreateInstance(plugin.GetType("NzbDrone.Core.Download.Clients.Bandcamp.BandcampApiClient", true)!, wrapper, logger)!;
            var readerType = plugin.GetType(Indexers + "BandcampImapMailboxReader", true)!;
            var reader = Activator.CreateInstance(readerType, logger)!;
            readerType.GetProperty("CertificateValidationOverride", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(reader, new RemoteCertificateValidationCallback(server.ValidateCertificate));
            var cache = Activator.CreateInstance(plugin.GetType(Indexers + "BandcampEmailReleaseCache", true)!)!;
            var statusCalls = new List<string>();

            var indexerType = plugin.GetType(Indexers + "BandcampEmailIndexer", true)!;
            var ctor = indexerType.GetConstructors().Single();
            var indexer = ctor.Invoke(ctor.GetParameters().Select(p => p.ParameterType.Name switch
            {
                "IHttpClient" => http,
                "BandcampApiClient" => api,
                "IBandcampMailboxReader" => reader,
                "IBandcampEmailReleaseCache" => cache,
                "IBandcampSessionProviderRegistry" => EmptyBoundary.Create(p.ParameterType),
                "IIndexerStatusService" => EmptyBoundary.Create(p.ParameterType, (m, a) => { statusCalls.Add(m.Name); return null; }),
                "IConfigService" or "IParsingService" => EmptyBoundary.Create(p.ParameterType),
                "Logger" => logger,
                _ => throw new InvalidOperationException("Unexpected indexer dependency: " + p.ParameterType)
            }).ToArray());

            var definition = Activator.CreateInstance(core.GetType("NzbDrone.Core.Indexers.IndexerDefinition", true)!)!;
            Set(definition, "Id", 5);
            Set(definition, "Name", "Bandcamp Email");
            Set(definition, "Implementation", "BandcampEmailIndexer");
            Set(definition, "Settings", settings);
            Set(indexer, "Definition", definition);

            var test = indexerType.GetMethod("Test", Type.EmptyTypes)!.Invoke(indexer, null)!;
            observed["testValid"] = IsValid(test).ToString();
            checks.Add(IsValid(test));

            var fetch = (Task)indexerType.GetMethod("FetchRecent")!.Invoke(indexer, null)!;
            fetch.GetAwaiter().GetResult();
            var releases = ((IEnumerable)fetch.GetType().GetProperty("Result")!.GetValue(fetch)!).Cast<object>().ToList();
            var release = releases.SingleOrDefault();
            observed["releases"] = releases.Count.ToString();
            observed["title"] = Get(release, "Title");
            observed["downloadUrlMatches"] = (Get(release, "DownloadUrl") == Link + "#format=flac").ToString();
            observed["protocol"] = Get(release, "DownloadProtocol");
            observed["guidPrefix"] = Get(release, "Guid")?.Split('-')[0];
            observed["pageReads"] = pageReads.ToString();
            observed["statusCalls"] = string.Join(",", statusCalls);
            checks.Add(releases.Count == 1 &&
                       observed["title"] == "Probe Artist - Probe Album [WEB] [FLAC]" &&
                       observed["downloadUrlMatches"] == "True" &&
                       observed["protocol"] == "BandcampDownloadProtocol" &&
                       observed["guidPrefix"] == "5_bandcamp" &&
                       pageReads == 1 &&
                       statusCalls.Contains("RecordSuccess"));

            // 5. The mailbox was only read.
            var names = server.CommandNames;
            var fetches = server.Commands.Where(c => c.Contains(" FETCH ", StringComparison.OrdinalIgnoreCase)).ToList();
            observed["imapCommands"] = string.Join(",", names.Distinct());
            var readOnly = names.Contains("EXAMINE") && !names.Any(Mutating.Contains) && fetches.Count > 0 &&
                           fetches.All(f => f.Contains("BODY.PEEK[", StringComparison.OrdinalIgnoreCase) && !f.Contains("BODY[", StringComparison.OrdinalIgnoreCase)) &&
                           server.Inbox.All(m => m.Flags.Count == 0);
            observed["readOnly"] = readOnly.ToString();
            checks.Add(readOnly);

            // 6. None of the runtime's own mail libraries were loaded for the plugin.
            var loadedMerged = context.Assemblies.Where(a => Merged.Contains(a.GetName().Name)).Select(a => a.GetName().Name).ToList();
            observed["runtimeMailAssembliesLoaded"] = string.Join(",", loadedMerged);
            checks.Add(loadedMerged.Count == 0);

            observed["checks"] = string.Join(",", checks);
            return (checks.All(c => c), observed, null);
        }
        catch (TargetInvocationException e)
        {
            return (false, observed, e.InnerException);
        }
        catch (Exception e)
        {
            observed["stack"] = e.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
            return (false, observed, e);
        }
    }

    private static bool ContainerScan(Assembly plugin, Assembly core, Assembly common, AssemblyLoadContext context, Dictionary<string, string?> observed)
    {
        var dryIoc = context.LoadFromAssemblyName(new AssemblyName("DryIoc"));
        var rulesType = dryIoc.GetType("DryIoc.Rules", true)!;
        var containerType = dryIoc.GetType("DryIoc.Container", true)!;
        var extensions = common.GetType("NzbDrone.Common.Composition.Extensions.ServiceCollectionExtensions", true)!;
        var withRules = extensions.GetMethod("WithNzbDroneRules")!;
        var configure = Delegate.CreateDelegate(typeof(Func<,>).MakeGenericType(rulesType, rulesType), withRules);
        var containerCtor = containerType.GetConstructors().First(c => c.GetParameters().FirstOrDefault()?.ParameterType == configure.GetType());
        var container = containerCtor.Invoke(containerCtor.GetParameters().Select((p, i) => i == 0 ? configure : p.DefaultValue).ToArray());
        try
        {
            var assemblies = (IList)Activator.CreateInstance(typeof(List<Assembly>))!;
            assemblies.Add(plugin);
            extensions.GetMethod("AutoAddServices")!.Invoke(null, new[] { container, assemblies });

            var interfaceMethods = containerType.GetInterfaces().SelectMany(i => i.GetMethods()).ToList();
            var registrationsMethod = interfaceMethods.First(m => m.Name == "GetServiceRegistrations" && m.GetParameters().Length == 0);
            var serviceTypes = ((IEnumerable)registrationsMethod.Invoke(container, null)!).Cast<object>()
                .Select(r => (Type)(r.GetType().GetField("ServiceType")?.GetValue(r) ?? r.GetType().GetProperty("ServiceType")!.GetValue(r))!).ToList();
            var leaked = serviceTypes.Count(t => MergedNamespaces.Any(n => t.Namespace?.StartsWith(n, StringComparison.Ordinal) == true));
            var hasReader = serviceTypes.Any(t => t.FullName == Indexers + "IBandcampMailboxReader");
            var hasCache = serviceTypes.Any(t => t.FullName == Indexers + "IBandcampEmailReleaseCache");
            var hasIndexer = serviceTypes.Any(t => t.FullName == Indexers + "BandcampEmailIndexer");

            // The cache must be a singleton, or each RSS sync would forget what it already read.
            var cacheType = plugin.GetType(Indexers + "IBandcampEmailReleaseCache", true)!;
            // IResolver.Resolve(Type serviceType, IfUnresolved ifUnresolved)
            var resolve = interfaceMethods.First(m => m.Name == "Resolve" && !m.IsGenericMethod && m.GetParameters().Length == 2 &&
                                                      m.GetParameters()[0].ParameterType == typeof(Type) && m.GetParameters()[1].ParameterType.IsEnum);
            object? Resolve() => resolve.Invoke(container, new[] { cacheType, Enum.ToObject(resolve.GetParameters()[1].ParameterType, 0) });
            var singleton = ReferenceEquals(Resolve(), Resolve());

            observed["containerServiceTypes"] = serviceTypes.Count.ToString();
            observed["containerMergedServiceTypes"] = leaked.ToString();
            observed["containerRegistersEmailIndexer"] = (hasReader && hasCache && hasIndexer).ToString();
            observed["releaseCacheSingleton"] = singleton.ToString();

            var blocklist = Blocklist(core, container, interfaceMethods, resolve, observed);
            return leaked == 0 && hasReader && hasCache && hasIndexer && singleton && blocklist;
        }
        finally
        {
            (container as IDisposable)?.Dispose();
        }
    }

    // Lidarr only blocklists protocols that have an IBlocklistForProtocol. The plugin's one must be found by
    // the container scan, injected into the runtime's own BlocklistService, and make that service
    // blocklist a failed grab (DownloadFailedEvent with grab-history data) and reject the same release.
    private static bool Blocklist(Assembly core, object container, List<MethodInfo> interfaceMethods, MethodInfo resolve, Dictionary<string, string?> observed)
    {
        var protocolType = core.GetType("NzbDrone.Core.Blocklisting.IBlocklistForProtocol", true)!;
        var repositoryType = core.GetType("NzbDrone.Core.Blocklisting.IBlocklistRepository", true)!;
        var rowType = core.GetType("NzbDrone.Core.Blocklisting.Blocklist", true)!;
        var rows = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType))!;
        var repository = EmptyBoundary.Create(repositoryType, (method, args) =>
        {
            switch (method.Name)
            {
                case "Insert":
                    rows.Add(args![0]);
                    return args[0];
                case "BlocklistedByTitle":
                    var matches = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType))!;
                    foreach (var row in rows)
                    {
                        if (Equals(Get(row, "ArtistId"), args![0]!.ToString()) && Get(row, "SourceTitle")!.Contains((string)args[1]!))
                            matches.Add(row);
                    }
                    return matches;
                default:
                    throw new InvalidOperationException("Unexpected blocklist repository call: " + method.Name);
            }
        });

        // Lidarr registers its repositories from Lidarr.Core; here the in-memory one stands in.
        var registerInstance = container.GetType().Assembly.GetTypes()
            .Where(t => t.FullName == "DryIoc.Registrator").SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .FirstOrDefault(m => m.Name == "RegisterInstance" && !m.IsGenericMethod && m.GetParameters().Length >= 3 &&
                                 m.GetParameters()[1].ParameterType == typeof(Type) && m.GetParameters()[2].ParameterType == typeof(object));
        if (registerInstance == null)
            throw new InvalidOperationException("DryIoc Registrator.RegisterInstance(IRegistrator, Type, object, ...) not found");
        registerInstance.Invoke(null, registerInstance.GetParameters().Select((p, i) => i switch
        {
            0 => container,
            1 => repositoryType,
            2 => repository,
            _ => p.HasDefaultValue ? p.DefaultValue : null
        }).ToArray());

        object? Resolve(Type type) => resolve.Invoke(container, new[] { type, Enum.ToObject(resolve.GetParameters()[1].ParameterType, 0) });
        var all = ((IEnumerable)Resolve(typeof(IEnumerable<>).MakeGenericType(protocolType))!).Cast<object>().ToList();
        var bandcamp = all.SingleOrDefault(b => b.GetType().FullName == "NzbDrone.Core.Indexers.BandcampBlocklist");
        observed["blocklistForProtocol"] = string.Join(",", all.Select(b => b.GetType().Name + ":" + Get(b, "Protocol")));

        // The runtime's own BlocklistService, composed by the container (auto concrete resolution).
        var service = Resolve(core.GetType("NzbDrone.Core.Blocklisting.BlocklistService", true)!)!;
        var failed = Activator.CreateInstance(core.GetType("NzbDrone.Core.Download.DownloadFailedEvent", true)!)!;
        const string title = "Probe Artist - Probe Album [WEB] [FLAC]";
        var published = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        Set(failed, "ArtistId", 3);
        Set(failed, "AlbumIds", new List<int> { 30 });
        Set(failed, "SourceTitle", title);
        Set(failed, "Message", "Bandcamp says the emailed download link has expired");
        Set(failed, "Data", new Dictionary<string, string>
        {
            ["indexer"] = "Bandcamp Email",
            ["publishedDate"] = published.ToString("s") + "Z",
            ["size"] = "10485760",
            ["protocol"] = "BandcampDownloadProtocol",
            ["downloadUrl"] = Link + "#format=flac"
        });
        service.GetType().GetMethod("Handle", new[] { failed.GetType() })!.Invoke(service, new[] { failed });

        // A failed purchase from the collection: Lidarr writes a row, but it must block nothing.
        const string paidTitle = "Probe Artist - Paid Album [WEB] [FLAC]";
        const string paidLink = "https://bandcamp.com/download?from=collection&payment_id=2000000002&sig=0123456789abcdef0123456789abcdef&sitem_id=3000000002#format=flac";
        var paid = Activator.CreateInstance(failed.GetType())!;
        Set(paid, "ArtistId", 3);
        Set(paid, "AlbumIds", new List<int> { 31 });
        Set(paid, "SourceTitle", paidTitle);
        Set(paid, "Message", "Bandcamp request failed; check network and service availability");
        Set(paid, "Data", new Dictionary<string, string>
        {
            ["indexer"] = "Bandcamp",
            ["publishedDate"] = published.ToString("s") + "Z",
            ["size"] = "10485760",
            ["protocol"] = "BandcampDownloadProtocol",
            ["downloadUrl"] = paidLink
        });
        service.GetType().GetMethod("Handle", new[] { paid.GetType() })!.Invoke(service, new[] { paid });

        object Offer(DateTime date, string releaseTitle = title, string indexer = "Bandcamp Email", string url = Link + "#format=flac")
        {
            var release = Activator.CreateInstance(core.GetType("NzbDrone.Core.Parser.Model.ReleaseInfo", true)!)!;
            Set(release, "Title", releaseTitle);
            Set(release, "Indexer", indexer);
            Set(release, "PublishDate", date);
            Set(release, "DownloadUrl", url);
            Set(release, "DownloadProtocol", "BandcampDownloadProtocol");
            return release;
        }

        var blocklisted = service.GetType().GetMethod("Blocklisted")!;
        var sameRejected = (bool)blocklisted.Invoke(service, new object[] { 3, Offer(published) })!;
        var laterClaimAllowed = !(bool)blocklisted.Invoke(service, new object[] { 3, Offer(published.AddDays(2)) })!;
        var purchaseRetried = !(bool)blocklisted.Invoke(service, new object[] { 3, Offer(published, paidTitle, "Bandcamp", paidLink) })!;
        observed["blocklistRows"] = rows.Count.ToString();
        observed["blocklistRejectsSameRelease"] = sameRejected.ToString();
        observed["blocklistAllowsLaterClaim"] = laterClaimAllowed.ToString();
        observed["blocklistRetriesPurchase"] = purchaseRetried.ToString();
        return bandcamp != null && rows.Count == 2 && sameRejected && laterClaimAllowed && purchaseRetried;
    }

    private static bool Schema(object settings, AssemblyLoadContext context, Dictionary<string, string?> observed)
    {
        var http = context.LoadFromAssemblyName(new AssemblyName("Lidarr.Http"));
        var builder = http.GetType("Lidarr.Http.ClientSchema.SchemaBuilder", true)!;
        // Newer builds localize labels through a service set at startup; echo the key back.
        var localization = builder.GetField("_localizationService", BindingFlags.Static | BindingFlags.NonPublic);
        localization?.SetValue(null, EmptyBoundary.Create(localization.FieldType, (m, a) =>
            m.Name == "GetLocalizedString" ? a![0] : m.ReturnType.IsValueType ? Activator.CreateInstance(m.ReturnType) : null));

        var fields = ((IEnumerable)builder.GetMethod("ToSchema")!.Invoke(null, new[] { settings })!).Cast<object>().ToList();
        var names = fields.Select(f => Get(f, "Name")).ToList();
        string? Privacy(string name) => Get(fields.Single(f => Get(f, "Name") == name), "Privacy");
        int Options(string name) => ((IEnumerable?)fields.Single(f => Get(f, "Name") == name).GetType().GetProperty("SelectOptions")!
            .GetValue(fields.Single(f => Get(f, "Name") == name)))?.Cast<object>().Count() ?? 0;
        observed["schemaFields"] = string.Join(",", names);
        observed["schemaPrivacy"] = $"username={Privacy("username")},password={Privacy("password")}";
        observed["schemaOptions"] = $"security={Options("security")},format={Options("format")}";

        // Lidarr saves provider settings by reading them back from these fields.
        var read = builder.GetMethods().Single(m => m.Name == "ReadFromSchema");
        var fieldList = Activator.CreateInstance(read.GetParameters()[0].ParameterType)!;
        foreach (var field in fields)
        {
            if (Get(field, "Name") == "port") field.GetType().GetProperty("Value")!.SetValue(field, 1993L);
            if (Get(field, "Name") == "format") field.GetType().GetProperty("Value")!.SetValue(field, 2L);
            ((IList)fieldList).Add(field);
        }
        var readArgs = read.GetParameters().Select((p, i) => i switch { 0 => fieldList, 1 => settings.GetType(), _ => (object?)settings }).ToArray();
        var roundTrip = read.Invoke(null, readArgs)!;
        observed["schemaRoundTrip"] = $"port={Get(roundTrip, "Port")},format={Get(roundTrip, "Format")},folder={Get(roundTrip, "Folder")}";

        return names.SequenceEqual(new[] { "host", "port", "security", "username", "password", "folder", "onlyFlagged", "lookbackDays", "format", "pageReadsPerSync" }) &&
               Privacy("username") == "Password" && Privacy("password") == "Password" &&
               Options("security") == 2 && Options("format") == 8 &&
               observed["schemaRoundTrip"] == "port=1993,format=2,folder=INBOX";
    }

    private static string DownloadPage()
    {
        const string blob = "{\"digital_items\":[{\"item_id\":3000000001,\"type\":\"a\",\"title\":\"Probe Album\",\"artist\":\"Probe Artist\"," +
                            "\"downloads\":{\"flac\":{\"url\":\"https://popplers5.bandcamp.com/download/album?enc=flac&id=3000000001&sig=0\",\"size_mb\":\"10MB\"}}}]}";
        return "<html><body><div id=\"pagedata\" data-blob=\"" + WebUtility.HtmlEncode(blob) + "\"></div></body></html>";
    }

    private static object Response(Assembly common, object request, string body)
    {
        var responseType = common.GetType("NzbDrone.Common.Http.HttpResponse", true)!;
        var header = Activator.CreateInstance(common.GetType("NzbDrone.Common.Http.HttpHeader", true)!);
        var ctor = responseType.GetConstructors().Single(c => c.GetParameters().Any(p => p.ParameterType == typeof(string)));
        var args = ctor.GetParameters().Select(p =>
            p.ParameterType == request.GetType() ? request :
            p.ParameterType == header!.GetType() ? header :
            p.ParameterType == typeof(string) ? body :
            p.ParameterType == typeof(HttpStatusCode) ? (object)HttpStatusCode.OK :
            p.HasDefaultValue ? p.DefaultValue : throw new InvalidOperationException("Unknown HttpResponse parameter: " + p)).ToArray();
        var response = ctor.Invoke(args);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(responseType).Invoke(null, new[] { response })!;
    }

    private static bool IsValid(object result) => (bool)result.GetType().GetProperty("IsValid")!.GetValue(result)!;

    private static string? Get(object? target, string property) => target?.GetType().GetProperty(property)?.GetValue(target)?.ToString();

    private static void Set(object target, string property, object value) => target.GetType().GetProperty(property)!.SetValue(target, value);
}
