global using NUnit.Framework;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Protest.Http;

namespace Protest.Tests;

public class ListenerTests {
    private Listener? listener;
    private Listener? wildcardListener;
    private int wildcardPort;
    private readonly DirectoryInfo? front;
    private int port;
    private string baseUrl = String.Empty;

    public ListenerTests() {
        DirectoryInfo baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        DirectoryInfo? repoRoot = baseDir.Parent?.Parent?.Parent?.Parent;

        if (repoRoot is null) {
            Assert.Fail("Could not determine repository root");
            return;
        }

        front = new DirectoryInfo(Path.Combine(repoRoot.FullName, "Protest", "Front"));

        if (!front.Exists) {
            Assert.Fail($"\"Front\" directory not found: {front.FullName}");
        }
    }

    [OneTimeSetUp]
    public void Setup() {
        //a free port, so a Pro-test instance already running on this machine doesn't fail the fixture
        port = FreePort();

        baseUrl = $"http://127.0.0.1:{port}";
        listener = new Listener("127.0.0.1", (ushort)port, front?.FullName);
        listener?.StartAsync();
    }

    [OneTimeTearDown]
    public void TearDown() {
        listener?.Stop();
        wildcardListener?.Stop();
    }

    [Test]
    public void Listener_RootPage_ReturnOK() {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/");

        using HttpClient httpClient = new HttpClient();
        HttpResponseMessage result = httpClient.Send(requestMessage);

        Assert.That(result.StatusCode == HttpStatusCode.OK || result.StatusCode == HttpStatusCode.Unauthorized, Is.True);
    }

    [Test]
    public void Listener_NonExistingPageUnauthenticated_ReturnUnauthorized() {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/i-dont-exists");

        using HttpClient httpClient = new HttpClient();
        HttpResponseMessage result = httpClient.Send(requestMessage);

        Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public void Contacts_PrivateResponse_IsNotCached() {
        Database? previous = DatabaseInstances.users;
        bool addressBook = Configuration.addressBook;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("protest-contacts-");
        try {
            DatabaseInstances.users = new Database("user", directory.FullName);
            Configuration.addressBook = false;
            using HttpClient client = new HttpClient();

            WithSession("/contacts", cookie => {
                using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/contacts");
                request.Headers.Add("Cookie", cookie);
                using HttpResponseMessage response = client.Send(request);
                Assert.Multiple(() => {
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                    Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
                });
            });

            using HttpRequestMessage anonymousRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/contacts");
            using HttpResponseMessage anonymous = client.Send(anonymousRequest);
            Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }
        finally {
            Configuration.addressBook = addressBook;
            DatabaseInstances.users = previous;
            directory.Delete();
        }
    }

    //the urls stay the same between releases, the browser must revalidate a static file instead of keeping it for a while
    [TestCase("loader.js")]
    [TestCase("ui.css")]
    [TestCase("mono/user.svg?light")]
    public async Task StaticAsset_WithItsEtag_ReturnsNotModified(string file) {
        using HttpClient client = new HttpClient();
        using HttpResponseMessage first = await client.GetAsync($"{baseUrl}/{file}");
        byte[] expected = await first.Content.ReadAsByteArrayAsync();
        EntityTagHeaderValue? etag = first.Headers.ETag;

        Assert.Multiple(() => {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(first.Headers.CacheControl?.NoCache, Is.True);
            Assert.That(first.Headers.CacheControl?.MaxAge, Is.Null);
            Assert.That(first.Headers.Vary, Does.Contain("Accept-Encoding"));
            Assert.That(etag, Is.Not.Null);
        });

        using HttpRequestMessage revalidate = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/{file}");
        revalidate.Headers.IfNoneMatch.Add(etag!);
        using HttpResponseMessage notModified = await client.SendAsync(revalidate);
        byte[] notModifiedBody = await notModified.Content.ReadAsByteArrayAsync();

        Assert.Multiple(() => {
            Assert.That(notModified.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));
            Assert.That(notModified.Headers.ETag, Is.EqualTo(etag));
            Assert.That(notModified.Headers.CacheControl?.NoCache, Is.True);
            Assert.That(notModifiedBody, Is.Empty);
        });

        //the 304 left the connection clean for the next request
        Assert.That(await client.GetByteArrayAsync($"{baseUrl}/{file}"), Is.EqualTo(expected));
    }

    [Test]
    public async Task StaticAsset_WithAnotherEtag_ReturnsTheFile() {
        using HttpClient client = new HttpClient();
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/loader.js");
        request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"from-an-older-release\"", true));
        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.Not.Empty);
    }

    //one weak tag covers the raw and compressed bodies, so they must hold the same content
    [TestCase("loader.js")]
    [TestCase("mono/user.svg", Description = "the dark icon a light one is made from")]
    public async Task StaticAsset_EveryEncoding_HasTheSameContentAndEtag(string file) {
        using HttpClient client = new HttpClient();
        using HttpRequestMessage gzipRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/{file}");
        gzipRequest.Headers.AcceptEncoding.ParseAdd("gzip");
        using HttpResponseMessage gzip = await client.SendAsync(gzipRequest);
        using HttpResponseMessage raw = await client.GetAsync($"{baseUrl}/{file}");

        using GZipStream unzip = new GZipStream(await gzip.Content.ReadAsStreamAsync(), CompressionMode.Decompress);
        using MemoryStream unzipped = new MemoryStream();
        await unzip.CopyToAsync(unzipped);
        byte[] rawBody = await raw.Content.ReadAsByteArrayAsync();

        Assert.Multiple(() => {
            Assert.That(gzip.Content.Headers.ContentEncoding, Does.Contain("gzip"));
            Assert.That(raw.Content.Headers.ContentEncoding, Is.Empty);
            Assert.That(raw.Headers.ETag?.IsWeak, Is.True);
            Assert.That(gzip.Headers.ETag, Is.EqualTo(raw.Headers.ETag));
            Assert.That(rawBody, Is.EqualTo(unzipped.ToArray()));
        });
    }

    [Test]
    public async Task StaticAsset_DarkAndLightIcon_HaveDifferentEtags() {
        using HttpClient client = new HttpClient();
        using HttpResponseMessage dark = await client.GetAsync($"{baseUrl}/mono/user.svg");
        using HttpResponseMessage light = await client.GetAsync($"{baseUrl}/mono/user.svg?light");

        Assert.That(light.Headers.ETag, Is.Not.EqualTo(dark.Headers.ETag));
    }

    //the root page is the app or the login page depending on the session, it is never stored or revalidated
    [Test]
    public async Task RootPage_IfNoneMatch_IsIgnored() {
        using HttpClient client = new HttpClient();
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/");
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using HttpResponseMessage response = await client.SendAsync(request);

        Assert.Multiple(() => {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            Assert.That(response.Headers.ETag, Is.Null);
        });
    }

    [Test]
    public void CsrfCheck_NoHostInReferrer_ReturnOk() {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/");

        using HttpClient httpClient = new HttpClient();
        HttpResponseMessage result = httpClient.Send(requestMessage);

        Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public void CsrfCheck_SameHostInReferrer_ReturnOk() {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/");
        requestMessage.Headers.Add("Referer", $"{baseUrl}/");

        using HttpClient httpClient = new HttpClient();
        HttpResponseMessage result = httpClient.Send(requestMessage);

        Assert.Multiple(() => {
            Assert.That(result.Headers.GetValues("Referrer-Policy"), Is.EqualTo(new[] { "same-origin" }));
            Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    //Behind a trusted proxy the client is the rightmost address our proxies did not add,
    //anything further left was sent by the client and must never become its address.
    [Test]
    public void ForwardedFor_ForgedLeftEntries_ShareTheClientRateLimit() {
        WithTrustedLoopbackProxy(() => {
            for (int i = 0; i < 10; i++) {
                Assert.That(SendWithForwardedFor(HttpMethod.Post, "/auth", $"6.6.6.{i}, 198.51.100.10"), Is.EqualTo(HttpStatusCode.Unauthorized));
            }

            Assert.That(SendWithForwardedFor(HttpMethod.Post, "/auth", "6.6.6.99, 198.51.100.10"), Is.EqualTo(HttpStatusCode.TooManyRequests));
        });
    }

    [TestCase("198.51.100.20")]
    [TestCase("not-an-address, 198.51.100.20")]
    [TestCase("6.6.6.6, 198.51.100.20, 127.0.0.1")]
    [TestCase("127.0.0.1, 198.51.100.20", Description = "forged loopback on the left")]
    [TestCase("  198.51.100.20  ,127.0.0.1 ", Description = "whitespace around entries")]
    [TestCase("2001:db8::20")]
    [TestCase("[2001:db8::20]:443", Description = "IPAddress drops the port of a bracketed IPv6 address")]
    public void ForwardedFor_ClientEntry_IsAccepted(string header) {
        WithTrustedLoopbackProxy(() => {
            Assert.That(SendWithForwardedFor(HttpMethod.Get, "/", header), Is.EqualTo(HttpStatusCode.OK));
        });
    }

    [TestCase("198.51.100.30, not-an-address")]
    [TestCase("198.51.100.30,")]
    [TestCase("198.51.100.30:51234", Description = "IPv4 with a port")]
    [TestCase(",")]
    [TestCase("unknown")]
    [TestCase("not-an-address, 127.0.0.1", Description = "reached while walking past the trusted proxy")]
    [TestCase("::1", Description = "loopback client")]
    [TestCase("::ffff:127.0.0.1")]
    [TestCase("127.1")]
    [TestCase("2130706433")]
    [TestCase("198.51.100.30, 127.0.0.2", Description = "loopback, but not the trusted proxy")]
    [TestCase("127.0.0.1", Description = "only the trusted proxy, which is loopback")]
    public void ForwardedFor_InvalidClientEntry_ReturnBadRequest(string header) {
        WithTrustedLoopbackProxy(() => {
            Assert.That(SendWithForwardedFor(HttpMethod.Get, "/", header), Is.EqualTo(HttpStatusCode.BadRequest));
        });
    }

    [Test]
    public void ForwardedFor_FromUntrustedPeer_ReturnBadRequest() {
        Assert.That(SendWithForwardedFor(HttpMethod.Get, "/", "198.51.100.40"), Is.EqualTo(HttpStatusCode.BadRequest));
    }

    //On Linux and macOS every request of a keep-alive connection shares one IPEndPoint. The client one request
    //took from X-Forwarded-For must not become the peer the next request on that connection is checked against.
    //The backdoor shows the peer here: a trusted loopback proxy that sends no header is refused.
    [Test]
    public void ForwardedFor_KeepAliveConnection_StartsEachRequestFromThePeer() {
        WithTrustedLoopbackProxy(() => WithBackdoor(() => {
            using TcpClient tcp = new TcpClient();
            tcp.ReceiveTimeout = 5_000;
            tcp.Connect(IPAddress.Loopback, port);
            NetworkStream stream = tcp.GetStream();

            Assert.That(SendOnConnection(stream, "198.51.100.50"), Is.EqualTo(HttpStatusCode.OK), "first client");
            Assert.That(SendOnConnection(stream, "198.51.100.51"), Is.EqualTo(HttpStatusCode.OK), "the peer is still the trusted proxy");
            Assert.That(SendOnConnection(stream, null), Is.EqualTo(HttpStatusCode.BadRequest), "the peer is the loopback proxy again");
        }));
    }

    //With the backdoor on, a proxy on this host that left the header out would pass it for every client it forwards.
    [Test]
    public void ForwardedFor_MissingFromTrustedLoopbackProxyWithBackdoor_ReturnBadRequest() {
        WithTrustedLoopbackProxy(() => WithBackdoor(() => {
            Assert.That(SendWithForwardedFor(HttpMethod.Get, "/", null), Is.EqualTo(HttpStatusCode.BadRequest));
        }));
    }

    [Test]
    public void ForwardedFor_MissingFromLoopbackClientWithBackdoor_ReturnOk() {
        WithBackdoor(() => {
            Assert.That(SendWithForwardedFor(HttpMethod.Get, "/version", null), Is.EqualTo(HttpStatusCode.OK));
        });
    }

    //A trusted proxy supplies the browser-facing host and scheme for the origin check.
    [Test]
    public void ForwardedHost_FromTrustedProxy_IsTheHostTheOriginIsCheckedAgainst() {
        WithTrustedLoopbackProxy(() => WithSession("/rbac/list", cookie => {
            HttpStatusCode Send(string origin, string? forwardedHost) =>
                SendWithForwardedHost("/rbac/list", cookie, origin, forwardedHost, "https");

            Assert.Multiple(() => {
                Assert.That(Send("https://proxy.test:4443", "proxy.test:4443"), Is.EqualTo(HttpStatusCode.OK));
                Assert.That(Send("https://proxy.test", "proxy.test"), Is.EqualTo(HttpStatusCode.OK), "default port");
                Assert.That(Send("https://PROXY.TEST:443", "proxy.test"), Is.EqualTo(HttpStatusCode.OK), "explicit default port and case");
                Assert.That(Send("https://proxy.test:8443", "proxy.test"), Is.EqualTo(HttpStatusCode.Forbidden), "different port");
                Assert.That(Send("http://proxy.test", "proxy.test"), Is.EqualTo(HttpStatusCode.Forbidden), "different scheme");
                Assert.That(Send("https://evil.test:4443", "proxy.test:4443"), Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That(Send("https://proxy.test:4443", null), Is.EqualTo(HttpStatusCode.Forbidden), "the backend address is compared");
            });
        }));
    }

    [TestCase("https", false)]
    [TestCase("ftp", true)]
    [TestCase("https,http", true)]
    public void ForwardedProto_InvalidOrUntrusted_ReturnBadRequest(string proto, bool trusted) {
        void Send() {
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/");
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", proto);
            using HttpClient client = new HttpClient();
            using HttpResponseMessage response = client.Send(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        }

        if (trusted) {
            WithTrustedLoopbackProxy(Send);
        }
        else {
            Send();
        }
    }

    [Test]
    public void ForwardedHost_FromUntrustedPeer_ReturnBadRequest() {
        Assert.That(SendWithForwardedHost("/", null, null, "proxy.test:4443"), Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public void ForwardedHost_WithSeveralEntries_ReturnBadRequest() {
        WithTrustedLoopbackProxy(() => {
            Assert.That(SendWithForwardedHost("/", null, null, "evil.test, proxy.test:4443"), Is.EqualTo(HttpStatusCode.BadRequest));
        });
    }

#if DEBUG
    //Without Domain the cookie stays on the host the browser used, never the backend address a proxy puts in Host.
    //Debug builds skip TOTP, so the password alone signs in.
    [Test]
    public void SignIn_SessionCookie_IsHostOnly() {
        const string username = "unit-test-sign-in";
        Auth.rbac[username] = new Auth.AccessControl {
            username      = username,
            passwordHash  = Cryptography.HashUsernameAndPassword(username, "unit-test-password"),
            authorization = [],
            accessPath    = []
        };

        try {
            using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth");
            requestMessage.Headers.Add("Origin", baseUrl);
            requestMessage.Content = new StringContent($"x\u007F{username}\u007Funit-test-password");

            using HttpClient httpClient = new HttpClient(new SocketsHttpHandler { UseCookies = false });
            using HttpResponseMessage result = httpClient.Send(requestMessage);
            result.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies);

            Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(setCookies, Has.One.StartsWith($"{Auth.SESSION_COOKIE}=").And.Contains("; Path=/;").And.Not.Contains("Domain"));
        }
        finally {
            Auth.rbac.TryRemove(username, out _);
            foreach (Auth.Session session in Auth.sessions.Values.Where(o => o.access.username == username)) {
                Auth.sessions.TryRemove(session.sessionId, out _);
            }
        }
    }
#endif

    //Sign-in runs before the session checks, from another origin it is refused before the rate limit counts it
    [TestCase("cross-site")]
    [TestCase("same-site", Description = "another port of this host")]
    [TestCase("none", Description = "typed, bookmarked, or opened from another application")]
    public void Auth_FromAnotherOrigin_ReturnForbidden(string fetchSite) {
        Assert.That(SendAuth(fetchSite), Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public void Auth_FromSameOrigin_IsHandled() {
        Assert.That(SendAuth("same-origin"), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public void Auth_IncompleteBody_TimesOutAndClosesConnection() {
        IPAddress clientIp = IPAddress.Parse("198.51.100.90");
        WithTrustedLoopbackProxy(() => {
            using TcpClient tcp = new TcpClient { ReceiveTimeout = 10_000 };
            tcp.Connect(IPAddress.Loopback, port);
            using NetworkStream stream = tcp.GetStream();
            stream.Write(Encoding.ASCII.GetBytes($"POST /auth HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: {baseUrl}\r\nX-Forwarded-For: {clientIp}\r\nContent-Length: 32\r\n\r\nx"));

            try {
                //the managed listener can send 408, http.sys can reset before sending a response
                int first = stream.ReadByte();
                if (first >= 0) {
                    Assert.That(ReadResponseHead(stream, ((char)first).ToString()), Does.StartWith("HTTP/1.1 408 "));
                }
            }
            catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset }) { }

            Assert.That(Auth.rateLimitLog.TryRemove(clientIp, out _), Is.True);
        });
    }

    [Test]
    public void Auth_FromSameOrigin_RejectsGet() {
        using HttpClient client = new HttpClient();
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/auth");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");

        using HttpResponseMessage response = client.Send(request);
        Assert.Multiple(() => {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
            Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        });
    }

    [Test]
    public void Logout_GetDoesNotRevokeSession() {
        WithSession("/logout", cookie => {
            using HttpClient client = new HttpClient();
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/logout");
            request.Headers.Add("Cookie", cookie);
            request.Headers.Referrer = new Uri(baseUrl);

            using HttpResponseMessage response = client.Send(request);
            Assert.Multiple(() => {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
                Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
                Assert.That(Auth.sessions.ContainsKey(cookie[(cookie.IndexOf('=') + 1)..]), Is.True);
            });
        });
    }

    [TestCase("device")]
    [TestCase("user")]
    public void DatabaseWrites_RequirePostForSaveAndDeleteForRemoval(string kind) {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("protest-methods-");
        Database? previous = kind == "device" ? DatabaseInstances.devices : DatabaseInstances.users;
        Database database = new Database(kind, directory.FullName);
        if (kind == "device") DatabaseInstances.devices = database;
        else DatabaseInstances.users = database;

        string file = Database.GenerateFilename();
        string savePath = $"/db/{kind}/save";
        string deletePath = $"/db/{kind}/delete";

        try {
            using HttpClient client = new HttpClient();
            HttpResponseMessage Send(HttpMethod method, string path, string cookie, string origin, string? body = null) {
                using HttpRequestMessage request = new HttpRequestMessage(method, $"{baseUrl}{path}?file={file}");
                request.Headers.Add("Cookie", cookie);
                request.Headers.Add("Origin", origin);
                if (body is not null) request.Content = new StringContent(body);
                return client.Send(request);
            }

            WithSession(savePath, cookie => {
                const string body = "{\"name\":{\"v\":\"test entry\"}}";
                using HttpResponseMessage rejected = Send(HttpMethod.Get, savePath, cookie, baseUrl, body);
                Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
                Assert.That(database.GetEntry(file), Is.Null);

                using HttpResponseMessage saved = Send(HttpMethod.Post, savePath, cookie, baseUrl, body);
                Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(database.GetEntry(file), Is.Not.Null);
            });

            WithSession(deletePath, cookie => {
                foreach (HttpMethod method in new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Post }) {
                    using HttpResponseMessage rejected = Send(method, deletePath, cookie, baseUrl);
                    Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
                    Assert.That(rejected.Content.Headers.Allow, Is.EqualTo(new[] { "DELETE" }));
                }

                using HttpResponseMessage crossOrigin = Send(HttpMethod.Delete, deletePath, cookie, "http://evil.test");
                Assert.That(crossOrigin.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That(database.GetEntry(file), Is.Not.Null);

                using HttpResponseMessage deleted = Send(HttpMethod.Delete, deletePath, cookie, baseUrl);
                Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(database.GetEntry(file), Is.Null);
            });
        }
        finally {
            if (kind == "device") DatabaseInstances.devices = previous;
            else DatabaseInstances.users = previous;
            File.Delete(Path.Join(directory.FullName, file));
            directory.Delete();
        }
    }

    [TestCase(null, null, HttpStatusCode.Forbidden)]
    [TestCase(null, "https://evil.test/", HttpStatusCode.Forbidden)]
    [TestCase("null", null, HttpStatusCode.Forbidden)]
    [TestCase("null", "self", HttpStatusCode.Forbidden)]
    [TestCase(null, "self", HttpStatusCode.OK)]
    [TestCase("self", null, HttpStatusCode.OK)]
    [TestCase(null, "wrong-port", HttpStatusCode.Forbidden)]
    [TestCase(null, "wrong-scheme", HttpStatusCode.Forbidden)]
    public void Csrf_LogoutWithoutFetchMetadata_RequiresOwnOrigin(string? origin, string? referer, HttpStatusCode expected) {
        WithSession("/logout", cookie => {
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/logout");
            request.Headers.Add("Cookie", cookie);
            if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin == "self" ? baseUrl : origin);
            if (referer is not null) request.Headers.TryAddWithoutValidation("Referer", referer switch {
                "self" => $"{baseUrl}/",
                "wrong-port" => "http://127.0.0.1/",
                "wrong-scheme" => $"https://127.0.0.1:{port}/",
                _ => referer
            });

            using HttpClient client = new HttpClient();
            using HttpResponseMessage response = client.Send(request);
            Assert.Multiple(() => {
                Assert.That(response.StatusCode, Is.EqualTo(expected));
                Assert.That(Auth.sessions.ContainsKey(cookie[(cookie.IndexOf('=') + 1)..]), Is.EqualTo(expected != HttpStatusCode.OK));
            });
        });
    }

    [TestCase(true, HttpStatusCode.NotFound)]
    [TestCase(false, HttpStatusCode.Forbidden)]
    public void WebSocket_OriginMustMatchEvenWithSameOriginFetchMetadata(bool sameOrigin, HttpStatusCode expected) {
        WithSession("/ws/test", cookie => {
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/ws/test");
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            request.Headers.Add("Origin", sameOrigin ? baseUrl : $"https://127.0.0.1:{port}");
            request.Headers.Add("Connection", "Upgrade");
            request.Headers.Add("Upgrade", "websocket");
            request.Headers.Add("Sec-WebSocket-Version", "13");
            request.Headers.Add("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
            using HttpClient client = new HttpClient();
            using HttpResponseMessage response = client.Send(request);
            Assert.That(response.StatusCode, Is.EqualTo(expected));
        });
    }

    [Test]
    public void Auth_WithoutOriginMetadata_IsRejectedBeforeRateLimit() {
        int before = Auth.rateLimitLog.TryGetValue(IPAddress.Loopback, out ConcurrentQueue<long>? attempts) ? attempts.Count : 0;
        using HttpClient client = new HttpClient();
        using HttpResponseMessage response = client.PostAsync($"{baseUrl}/auth", new StringContent("x\u007Fnobody\u007Fwrong")).Result;
        Assert.Multiple(() => {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(Auth.rateLimitLog.TryGetValue(IPAddress.Loopback, out attempts) ? attempts.Count : 0, Is.EqualTo(before));
        });
    }

    //An unknown username is hashed like a wrong password, so the response time doesn't tell which usernames exist
    [Test]
    public void Auth_UnknownUsername_TakesAsLongAsAWrongPassword() {
        const string username = "unit-test-timing";
        Auth.rbac[username] = new Auth.AccessControl {
            username      = username,
            passwordHash  = Cryptography.HashUsernameAndPassword(username, "unit-test-password"),
            authorization = [],
            accessPath    = []
        };

        try {
            WithTrustedLoopbackProxy(() => {
                TimeSpan wrongPassword   = TimeAuth($"x\u007F{username}\u007Fwrong-password");
                TimeSpan unknownUsername = TimeAuth("x\u007Funit-test-nobody\u007Fwrong-password");

                //the hash takes far longer than the rest of the request, without it the unknown username answers almost at once
                Assert.That(unknownUsername, Is.GreaterThan(wrongPassword / 2));
            });
        }
        finally {
            Auth.rbac.TryRemove(username, out _);
        }
    }

    [Test]
    public void RateLimit_HostsWithNoAttemptInTheWindow_AreEvicted() {
        IPAddress idle   = IPAddress.Parse("203.0.113.70");
        IPAddress active = IPAddress.Parse("203.0.113.71");
        long now = DateTime.UtcNow.Ticks;

        Auth.rateLimitLog[idle]   = new ConcurrentQueue<long>([now - TimeSpan.TicksPerMinute * 11]);
        Auth.rateLimitLog[active] = new ConcurrentQueue<long>([now - TimeSpan.TicksPerMinute * 11, now - TimeSpan.TicksPerMinute]);

        try {
            Auth.EvictIdleRateLimits(now);

            Assert.That(Auth.rateLimitLog.ContainsKey(idle), Is.False);
            Assert.That(Auth.rateLimitLog.TryGetValue(active, out ConcurrentQueue<long>? timestamps) ? timestamps.Count : 0, Is.EqualTo(1), "the attempt still in the window is kept");
        }
        finally {
            Auth.rateLimitLog.TryRemove(idle, out _);
            Auth.rateLimitLog.TryRemove(active, out _);
        }
    }

    //DNS rebinding: a page whose name now points to 127.0.0.1 is same-origin to itself, only a listener on a wildcard prefix
    //takes a Host it doesn't know, with the backdoor on it must refuse it
    [TestCase("evil.test", true,  HttpStatusCode.BadRequest)]
    [TestCase("localhost", true,  HttpStatusCode.OK)]
    [TestCase("127.0.0.1", true,  HttpStatusCode.OK)]
    [TestCase("evil.test", false, HttpStatusCode.Unauthorized, Description = "without the backdoor it has no session")]
    public void Backdoor_LoopbackClientNamingAnotherHost(string hostName, bool backdoor, HttpStatusCode expected) {
        StartWildcardListener();

        bool original = Configuration.backdoor;
        Configuration.backdoor = backdoor;
        try {
            using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{wildcardPort}/rbac/list");
            requestMessage.Headers.Host = $"{hostName}:{wildcardPort}";
            requestMessage.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");

            using HttpClient httpClient = new HttpClient();
            using HttpResponseMessage result = httpClient.Send(requestMessage);
            Assert.That(result.StatusCode, Is.EqualTo(expected));
        }
        finally {
            Configuration.backdoor = original;
        }
    }

    [Test]
    public void CreateUser_PasswordFromTheBody_IsKeptAsTyped() {
        const string username = "unit-test-body-password";
        WithSession("/rbac/create", cookie => {
            try {
                string response = SendCreateUser(cookie, $"username={username}", "{\"password\":\"pa%41ss\",\"authorization\":[\"devices:read\"]}");

                Assert.That(response, Is.EqualTo("{\"status\":\"ok\"}"));
                Assert.That(Auth.rbac[username].passwordHash, Is.EqualTo(Cryptography.HashUsernameAndPassword(username, "pa%41ss")));
                Assert.That(Auth.rbac[username].authorization, Is.EqualTo(new[] { "devices:read" }));
            }
            finally {
                Auth.rbac.TryRemove(username, out _);
                File.Delete(Path.Join(Data.DIR_RBAC, username));
            }
        });
    }

    [Test]
    public void CreateUser_PasswordInTheUrl_IsIgnored() {
        WithSession("/rbac/create", cookie => {
            string response = SendCreateUser(cookie, "username=unit-test-url-password&password=from-the-url", "{\"authorization\":[]}");
            Assert.That(response, Does.Contain("please enter password"));
            Assert.That(Auth.rbac.ContainsKey("unit-test-url-password"), Is.False);
        });
    }

    [TestCase("[\"devices:read\"]", Description = "the former body, only the permissions")]
    [TestCase("not json")]
    public void CreateUser_BodyThatIsNotTheJsonObject_IsInvalid(string body) {
        WithSession("/rbac/create", cookie => {
            string response = SendCreateUser(cookie, "username=unit-test-invalid-body", body);
            Assert.That(response, Is.EqualTo(Encoding.UTF8.GetString(Data.CODE_INVALID_ARGUMENT)));
            Assert.That(Auth.rbac.ContainsKey("unit-test-invalid-body"), Is.False);
        });
    }

    //built once, the listener takes seconds to load the front-end
    private void StartWildcardListener() {
        if (wildcardListener is not null) return;

        wildcardPort = FreePort();
        try {
            wildcardListener = new Listener([$"http://+:{wildcardPort}/"], front?.FullName);
        }
        catch (HttpListenerException) {
            Assert.Ignore("A wildcard prefix needs a URL reservation on this platform");
        }

        _ = wildcardListener.StartAsync();
    }

    private static int FreePort() {
        using TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static void WithBackdoor(Action test) {
        bool backdoor = Configuration.backdoor;
        Configuration.backdoor = true;
        try {
            test();
        }
        finally {
            Configuration.backdoor = backdoor;
        }
    }

    private static void WithTrustedLoopbackProxy(Action test) {
        bool added = Configuration.trustedProxies.Add(IPAddress.Loopback);
        try {
            test();
        }
        finally {
            if (added) Configuration.trustedProxies.Remove(IPAddress.Loopback);
        }
    }

    [Test, NonParallelizable]
    public void AresAgentsPreserveKeysAndDiscardLegacyDescriptions() {
        byte[]? originalKey = Configuration.DB_KEY;
        byte[]? originalIv = Configuration.DB_KEY_IV;
        Configuration.DB_KEY = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        Configuration.DB_KEY_IV = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        string apiKey = $"test-key-{Guid.NewGuid()}";
        string name = $"Ares test {Guid.NewGuid()}";
        string? agentId = null;
        using HttpClient client = new HttpClient();

        string Send(string path, HttpMethod method, string? body = null) {
            string result = String.Empty;
            WithSession(path.Split('?')[0], cookie => {
                using HttpRequestMessage request = new HttpRequestMessage(method, $"{baseUrl}{path}");
                request.Headers.Add("Cookie", cookie);
                request.Headers.Add("Origin", baseUrl);
                if (body is not null) request.Content = new StringContent(body);
                using HttpResponseMessage response = client.Send(request);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                result = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            });
            return result;
        }

        try {
            using JsonDocument created = JsonDocument.Parse(Send("/config/ares/save", HttpMethod.Post, JsonSerializer.Serialize(new { type = "openai", name, key = apiKey, enabled = true })));
            agentId = created.RootElement.GetProperty("id").GetString();

            string path = Path.Join(Data.DIR_ARES_AGENTS, $"{agentId}.json");
            string envelope = File.ReadAllText(path);
            Assert.That(envelope, Does.Not.Contain(apiKey));

            using JsonDocument stored = JsonDocument.Parse(envelope);
            Assert.That(stored.RootElement.TryGetProperty("description", out _), Is.False);
            Assert.That(File.Exists(Path.Join(Data.DIR_INTEGRATION, $"{agentId}.json")), Is.False);

            string secret = stored.RootElement.GetProperty("secret").GetString()!;
            string decrypted = Encoding.UTF8.GetString(Cryptography.Decrypt(Convert.FromBase64String(secret), Configuration.DB_KEY, Configuration.DB_KEY_IV));
            Assert.That(decrypted, Is.EqualTo(apiKey));

            //Entries saved before descriptions were removed still open and can be updated.
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new {
                id = agentId, type = "openai", name, enabled = true, secret, description = "legacy description"
            }));

            string fetched = Send($"/config/ares/get?id={agentId}", HttpMethod.Get);
            Assert.That(fetched, Does.Not.Contain(apiKey).And.Not.Contain("secret"));

            using JsonDocument opened = JsonDocument.Parse(fetched);
            Assert.That(opened.RootElement.GetProperty("name").GetString(), Is.EqualTo(name));
            Assert.That(opened.RootElement.TryGetProperty("description", out _), Is.False);

            using JsonDocument staleChat = JsonDocument.Parse(Send($"/ares/chat?id={agentId}", HttpMethod.Post, JsonSerializer.Serialize(new { model = "selected-model", revision = "stale", messages = new[] { new { role = "user", content = "Hello" } } })));
            Assert.That(staleChat.RootElement.GetProperty("error").GetString(), Does.Contain("settings changed"));

            using JsonDocument available = JsonDocument.Parse(Send("/ares/agents", HttpMethod.Get));
            JsonElement enabledAgent = available.RootElement.EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == agentId);
            Assert.That(enabledAgent.GetProperty("name").GetString(), Is.EqualTo(name));
            Assert.That(enabledAgent.TryGetProperty("secret", out _), Is.False);

            using JsonDocument legacyList = JsonDocument.Parse(Send("/config/ares/list", HttpMethod.Get));
            JsonElement legacyAgent = legacyList.RootElement.EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == agentId);
            Assert.That(legacyAgent.TryGetProperty("description", out _), Is.False);

            string beforeInvalidUpdate = File.ReadAllText(path);
            using JsonDocument invalidFlag = JsonDocument.Parse(Send("/config/ares/save", HttpMethod.Post, JsonSerializer.Serialize(new { id = agentId, name, enabled = "false" })));
            Assert.That(invalidFlag.RootElement.GetProperty("error").GetString(), Is.EqualTo("invalid argument"));

            using JsonDocument invalidKey = JsonDocument.Parse(Send("/config/ares/save", HttpMethod.Post, JsonSerializer.Serialize(new { id = agentId, name, key = 123 })));
            Assert.Multiple(() => {
                Assert.That(invalidKey.RootElement.GetProperty("error").GetString(), Is.EqualTo("invalid argument"));
                Assert.That(File.ReadAllText(path), Is.EqualTo(beforeInvalidUpdate));
            });

            string updated = Send("/config/ares/save", HttpMethod.Post, JsonSerializer.Serialize(new {
                id = agentId, name, key = "", enabled = false
            }));

            Assert.That(updated, Does.Contain("\"status\":\"ok\""));

            using JsonDocument edited = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Multiple(() => {
                Assert.That(edited.RootElement.GetProperty("secret").GetString(), Is.EqualTo(secret));
                Assert.That(edited.RootElement.TryGetProperty("description", out _), Is.False);
            });

            using JsonDocument listed = JsonDocument.Parse(Send("/config/ares/list", HttpMethod.Get));
            JsonElement agent = listed.RootElement.EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == agentId);
            Assert.That(agent.GetProperty("enabled").GetBoolean(), Is.False);

            using JsonDocument disabled = JsonDocument.Parse(Send("/ares/agents", HttpMethod.Get));
            Assert.That(disabled.RootElement.EnumerateArray().Any(entry => entry.GetProperty("id").GetString() == agentId), Is.False);

            string models = Send($"/ares/models?id={agentId}", HttpMethod.Get);
            Assert.That(models, Does.Contain("disabled"));
            string disabledChat = Send($"/ares/chat?id={agentId}", HttpMethod.Post, JsonSerializer.Serialize(new { model = "selected-model", revision = "stale", messages = new[] { new { role = "user", content = "Hello" } } }));
            Assert.That(disabledChat, Does.Contain("disabled"));

            string integration = Send($"/config/integration/get?id={agentId}", HttpMethod.Get);
            Assert.That(integration, Does.Contain("not found"));

            Send($"/config/ares/delete?id={agentId}", HttpMethod.Post);
            Assert.That(File.Exists(path), Is.False);

            using JsonDocument deleted = JsonDocument.Parse(Send($"/config/ares/get?id={agentId}", HttpMethod.Get));
            Assert.That(deleted.RootElement.GetProperty("error").GetString(), Is.EqualTo("not found"));

            using JsonDocument ollama = JsonDocument.Parse(Send("/config/ares/save", HttpMethod.Post, JsonSerializer.Serialize(new { type = "ollama", name = $"Ollama {Guid.NewGuid()}", enabled = true })));
            agentId = ollama.RootElement.GetProperty("id").GetString();

            using JsonDocument local = JsonDocument.Parse(Send($"/config/ares/get?id={agentId}", HttpMethod.Get));
            Assert.That(local.RootElement.GetProperty("endpoint").GetString(), Is.EqualTo("http://localhost:11434"));

            using JsonDocument localStored = JsonDocument.Parse(File.ReadAllText(Path.Join(Data.DIR_ARES_AGENTS, $"{agentId}.json")));
            Assert.That(localStored.RootElement.GetProperty("secret").GetString(), Is.Empty);

            string localName = local.RootElement.GetProperty("name").GetString()!;

            string ReadAgentRevision() {
                using JsonDocument agents = JsonDocument.Parse(Send("/ares/agents", HttpMethod.Get));
                return agents.RootElement.EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == agentId).GetProperty("revision").GetString()!;
            }

            string localRevision = ReadAgentRevision();
            Assert.That(ReadAgentRevision(), Is.EqualTo(localRevision));
            using JsonDocument invalidEndpoint = JsonDocument.Parse(Send("/config/ares/save", HttpMethod.Post, JsonSerializer.Serialize(new { id = agentId, name = localName, endpoint = "file:///tmp/ollama" })));
            Assert.That(invalidEndpoint.RootElement.GetProperty("error").GetString(), Does.Contain("server URL"));

            Send("/config/ares/save", HttpMethod.Post, JsonSerializer.Serialize(new { id = agentId, name = localName, endpoint = "http://ollama-host:11434/", key = "optional-key" }));
            string updatedRevision = ReadAgentRevision();
            Assert.That(updatedRevision, Is.Not.EqualTo(localRevision));

            Send("/config/ares/save", HttpMethod.Post, JsonSerializer.Serialize(new { id = agentId, name = localName, key = "" }));
            Assert.That(ReadAgentRevision(), Is.EqualTo(updatedRevision));

            using JsonDocument updatedLocal = JsonDocument.Parse(Send($"/config/ares/get?id={agentId}", HttpMethod.Get));
            Assert.Multiple(() => {
                Assert.That(updatedLocal.RootElement.GetProperty("endpoint").GetString(), Is.EqualTo("http://ollama-host:11434"));
                Assert.That(updatedLocal.RootElement.TryGetProperty("secret", out _), Is.False);
            });

            using JsonDocument keyedLocal = JsonDocument.Parse(File.ReadAllText(Path.Join(Data.DIR_ARES_AGENTS, $"{agentId}.json")));
            string localKey = Encoding.UTF8.GetString(Cryptography.Decrypt(Convert.FromBase64String(keyedLocal.RootElement.GetProperty("secret").GetString()!), Configuration.DB_KEY, Configuration.DB_KEY_IV));
            Assert.That(localKey, Is.EqualTo("optional-key"));
            Send($"/config/ares/delete?id={agentId}", HttpMethod.Post);
        }
        finally {
            Configuration.DB_KEY = originalKey;
            Configuration.DB_KEY_IV = originalIv;
            if (agentId is not null) File.Delete(Path.Join(Data.DIR_ARES_AGENTS, $"{agentId}.json"));
        }
    }

    private static void WithSession(string path, Action<string> test) {
        string sessionId = Guid.NewGuid().ToString();
        Auth.sessions[sessionId] = new Auth.Session {
            access    = new Auth.AccessControl { username = "unit-test-admin", authorization = [], accessPath = [path] },
            ip        = IPAddress.Loopback,
            sessionId = sessionId,
            loginDate = DateTime.UtcNow.Ticks,
            ttl       = TimeSpan.FromHours(1).Ticks
        };

        try {
            test($"{Auth.SESSION_COOKIE}={sessionId}");
        }
        finally {
            Auth.sessions.TryRemove(sessionId, out _);
        }
    }

    private HttpStatusCode SendWithForwardedHost(string path, string? cookie, string? origin, string? forwardedHost, string? forwardedProto = null) {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{path}");
        if (cookie is not null) requestMessage.Headers.Add("Cookie", cookie);
        if (origin is not null) requestMessage.Headers.TryAddWithoutValidation("Origin", origin);
        if (forwardedHost is not null) requestMessage.Headers.TryAddWithoutValidation("X-Forwarded-Host", forwardedHost);
        if (forwardedProto is not null) requestMessage.Headers.TryAddWithoutValidation("X-Forwarded-Proto", forwardedProto);

        using HttpClient httpClient = new HttpClient();
        using HttpResponseMessage result = httpClient.Send(requestMessage);
        return result.StatusCode;
    }

    private HttpStatusCode SendAuth(string fetchSite) {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth");
        requestMessage.Headers.TryAddWithoutValidation("Sec-Fetch-Site", fetchSite);
        requestMessage.Content = new StringContent("x\u007Fnobody\u007Fwrong");

        using HttpClient httpClient = new HttpClient();
        using HttpResponseMessage result = httpClient.Send(requestMessage);
        return result.StatusCode;
    }

    //from a client of its own behind the trusted loopback proxy, so it has its own rate limit
    private TimeSpan TimeAuth(string body) {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth");
        requestMessage.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.60");
        requestMessage.Headers.Add("Origin", baseUrl);
        requestMessage.Content = new StringContent(body);

        using HttpClient httpClient = new HttpClient();
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        using HttpResponseMessage result = httpClient.Send(requestMessage);
        stopwatch.Stop();

        Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        return stopwatch.Elapsed;
    }

    private string SendCreateUser(string cookie, string query, string body) {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/rbac/create?{query}");
        requestMessage.Headers.Add("Cookie", cookie);
        requestMessage.Headers.Add("Origin", baseUrl);
        requestMessage.Content = new StringContent(body);

        using HttpClient httpClient = new HttpClient();
        using HttpResponseMessage result = httpClient.Send(requestMessage);
        return result.Content.ReadAsStringAsync().Result;
    }

    private HttpStatusCode SendWithForwardedFor(HttpMethod method, string path, string? forwardedFor) {
        using HttpRequestMessage requestMessage = new HttpRequestMessage(method, $"{baseUrl}{path}");
        if (forwardedFor is not null) requestMessage.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        requestMessage.Headers.Add("Origin", baseUrl);
        if (method == HttpMethod.Post) requestMessage.Content = new StringContent("x\u007Fnobody\u007Fwrong");

        using HttpClient httpClient = new HttpClient();
        using HttpResponseMessage result = httpClient.Send(requestMessage);
        return result.StatusCode;
    }

    //HttpClient picks its own connections, this writes each request on the given one and reads the whole response off it
    private HttpStatusCode SendOnConnection(NetworkStream stream, string? forwardedFor) {
        string request = $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n"
            + (forwardedFor is null ? String.Empty : $"X-Forwarded-For: {forwardedFor}\r\n")
            + "\r\n";
        stream.Write(Encoding.ASCII.GetBytes(request));

        string[] lines = ReadResponseHead(stream).Split("\r\n");
        string? contentLength = lines.FirstOrDefault(o => o.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        if (contentLength is not null) {
            stream.ReadExactly(new byte[int.Parse(contentLength["Content-Length:".Length..].Trim())]);
        }

        return (HttpStatusCode)int.Parse(lines[0].Split(' ')[1]);
    }

    private static string ReadResponseHead(NetworkStream stream, string prefix = "") {
        StringBuilder head = new StringBuilder(prefix);
        while (!head.ToString().EndsWith("\r\n\r\n")) {
            int b = stream.ReadByte();
            if (b < 0) throw new EndOfStreamException("The listener closed the connection");
            head.Append((char)b);
        }

        return head.ToString();
    }
}
