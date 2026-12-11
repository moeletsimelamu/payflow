// PayFlow demo seed (docs/DEPLOYMENT.md, "Demo data"):  docker compose run --rm seed-demo
//
// Creates "Demo Coffee Roasters" through the public APIs, the way a reviewer or a merchant's server
// would: register and activate it, accept the owner's invitation, issue an API key, point a webhook
// endpoint at the reference sink, take payments of every simulated outcome, refund two of them,
// settle and pay out, then generate and reconcile the acquirer's statement for today with one of
// each discrepancy planted. It runs once: if the merchant exists, it reports that and stops.
//
// It runs in the gateway's network namespace, so https://localhost is Caddy. TLS is verified against
// Caddy's local CA, read from Caddy's admin API; nothing skips certificate checks.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

const string TradingName = "Demo Coffee Roasters";
const string OwnerEmail = "owner@demo-coffee.test";
const string SinkUrl = "http://webhook-sink:8080/webhooks";

var secrets = Environment.GetEnvironmentVariable("PAYFLOW_SECRETS") ?? "/run/payflow-secrets";
var baseUrl = new Uri(Environment.GetEnvironmentVariable("PAYFLOW_BASE_URL") ?? "https://localhost");
var caUrl = Environment.GetEnvironmentVariable("PAYFLOW_CA_URL") ?? "http://127.0.0.1:2019/pki/ca/local/certificates";
var sinkConfigUrl = Environment.GetEnvironmentVariable("PAYFLOW_SINK_CONFIG_URL") ?? "http://webhook-sink:8080/config";

string Secret(string name) => File.ReadAllText(Path.Combine(secrets, name)).Trim();

try
{
    var tls = await TrustCaddyAsync(caUrl);

    Step("Signing in as the PlatformAdmin");
    var admin = await Session.SignInAsync(baseUrl, tls, Secret("admin_email"), Secret("admin_password"), Secret("admin_totp_secret"));

    var existing = await admin.GetJsonAsync($"/api/merchants?search={Uri.EscapeDataString(TradingName)}");
    if (existing["items"]!.AsArray().FirstOrDefault(m => (string?)m!["tradingName"] == TradingName) is { } found)
    {
        Console.WriteLine($"""

            The demo is already seeded: {TradingName} is {found["id"]}.
            Its owner's password and API key were shown when it was created. To start again from an
            empty platform: docker compose down -v (this deletes all data), then up and seed again.
            """);
        return 0;
    }

    Step($"Registering {TradingName}");
    var registered = await admin.PostJsonAsync("/api/merchants", new
    {
        legalName = $"{TradingName} (Pty) Ltd",
        tradingName = TradingName,
        contactEmail = "ops@demo-coffee.test",
        countryCode = "ZA",
        currencies = new[]
        {
            new { currency = "ZAR", maxPaymentAmount = "50000.00", operatorRefundLimit = "500.00" },
            new { currency = "USD", maxPaymentAmount = "5000.00", operatorRefundLimit = "50.00" },
        },
        adminEmail = OwnerEmail,
        adminDisplayName = "Demo Owner",
    }, HttpStatusCode.Created);
    var merchantId = (string)registered["merchant"]!["id"]!;
    var invitation = (string)registered["adminInvitation"]!["invitationToken"]!;
    await admin.PostJsonAsync($"/api/merchants/{merchantId}/status", new { status = "Active", reason = (string?)null }, HttpStatusCode.OK);

    Step("Accepting the owner's invitation");
    var ownerPassword = RandomHex(18);
    using (var anonymous = await Session.AnonymousAsync(baseUrl, tls))
    {
        await anonymous.PostJsonAsync("/api/auth/accept-invitation",
            new { email = OwnerEmail, token = invitation, password = ownerPassword }, HttpStatusCode.NoContent);
    }

    var owner = await Session.SignInAsync(baseUrl, tls, OwnerEmail, ownerPassword, totpSecret: null);
    var key = await owner.PostJsonAsync($"/api/merchants/{merchantId}/api-keys", new { name = "demo" }, HttpStatusCode.Created);
    var apiKey = (string)key["secret"]!;

    Step("Pointing a webhook endpoint at the reference sink");
    var endpoint = await owner.PostJsonAsync($"/api/merchants/{merchantId}/webhook-endpoints",
        new { url = SinkUrl, description = "Demo receiver (tools/webhook-sink)", eventTypes = (string[])["*"] }, HttpStatusCode.Created);
    using (var sink = new HttpClient())
    {
        (await sink.PostAsJsonAsync(sinkConfigUrl, new { secret = (string)endpoint["secret"]! })).EnsureSuccessStatusCode();
    }

    using var merchant = MerchantApi(baseUrl, tls, apiKey);

    Step("Taking payments");
    var orders = new (string Amount, string Currency, string Method, string Description)[]
    {
        ("120.00", "ZAR", "sim_card_success", "Ethiopian Yirgacheffe, 1 kg"),
        ("64.50", "ZAR", "sim_card_success", "Flat white and croissant"),
        ("249.99", "ZAR", "sim_card_success", "Pour-over kit"),
        ("38.00", "ZAR", "sim_card_success", "Espresso"),
        ("410.00", "ZAR", "sim_card_success", "Monthly subscription"),
        ("89.90", "ZAR", "sim_card_success", "Kenya AA, 250 g"),
        ("1250.00", "ZAR", "sim_card_success", "Burr grinder"),
        ("55.00", "ZAR", "sim_card_success", "Cold brew"),
        ("175.00", "ZAR", "sim_card_success", "Gift card"),
        ("32.00", "USD", "sim_card_success", "Online order, international"),
        ("310.00", "ZAR", "sim_card_declined_insufficient_funds", "Espresso machine deposit"),
        ("99.00", "ZAR", "sim_card_declined_do_not_honour", "Barista class"),
        ("150.00", "ZAR", "sim_card_processor_error", "Catering order"),
        ("72.00", "ZAR", "sim_card_pending", "Bank-verified card, approved later"),
        ("140.00", "ZAR", "sim_card_pending", "Bank-verified card, approved later"),
        ("260.00", "ZAR", "sim_card_pending_then_declined", "Bank-verified card, declined later"),
    };
    var payments = new List<JsonNode>();
    for (var i = 0; i < orders.Length; i++)
    {
        var (amount, currency, method, description) = orders[i];
        var body = new { amount, currency, paymentMethod = method, merchantReference = $"order-{1001 + i}", description };
        var idempotencyKey = $"demo-order-{1001 + i}";
        payments.Add(await merchant.PostAsync("/v1/payments", body, idempotencyKey));
        if (i == 0)
        {
            // A merchant's retry with the same Idempotency-Key replays the first answer: no second charge.
            await merchant.PostAsync("/v1/payments", body, idempotencyKey);
        }
    }

    Step("Waiting for the pending payments to resolve (about 10 s)");
    foreach (var payment in payments.Where(p => (string?)p["status"] == "Pending"))
    {
        await UntilAsync(async () => (string?)(await merchant.GetAsync($"/v1/payments/{payment["id"]}"))["status"] != "Pending",
            TimeSpan.FromSeconds(90), $"payment {payment["id"]} to resolve");
    }

    Step("Refunding two payments");
    var refunds = new[]
    {
        await merchant.PostAsync($"/v1/payments/{payments[0]["id"]}/refunds", new { amount = "20.00", reason = "Bag arrived damaged" }, "demo-refund-1"),
        await merchant.PostAsync($"/v1/payments/{payments[3]["id"]}/refunds", new { reason = "Customer changed their mind" }, "demo-refund-2"),
    };
    foreach (var refund in refunds)
    {
        await UntilAsync(async () => (string?)(await merchant.GetAsync($"/v1/refunds/{refund["id"]}"))["status"] is "Succeeded" or "Failed",
            TimeSpan.FromSeconds(60), $"refund {refund["id"]} to complete");
    }

    Step("Settling and paying out");
    // Cut-off one second ago: everything above is in, and the cut-off is never in the future.
    var cutoff = DateTimeOffset.UtcNow.AddSeconds(-1);
    var run = await admin.PostJsonAsync("/api/settlements/runs", new { merchantId, cutoff }, HttpStatusCode.OK);
    var batches = run["created"]!.AsArray();
    foreach (var batch in batches)
    {
        await admin.PostJsonAsync($"/api/settlements/{batch!["id"]}/pay", new { simulateFailure = false }, HttpStatusCode.OK);
    }

    Step("Taking a few more payments, left unsettled");
    for (var i = 0; i < 3; i++)
    {
        await merchant.PostAsync("/v1/payments",
            new { amount = $"{45 + (i * 10)}.00", currency = "ZAR", paymentMethod = "sim_card_success", merchantReference = $"order-{2001 + i}", description = "Afternoon order" },
            $"demo-order-{2001 + i}");
    }

    Step("Reconciling today's acquirer statement, with one of each discrepancy planted");
    var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    var statement = await admin.PostJsonAsync("/api/reconciliation/statements/generate", new
    {
        periodStart = today,
        periodEnd = today,
        inject = new { missingExternal = 1, missingInternal = 1, amountMismatch = 1, currencyMismatch = 1, duplicateExternal = 1, statusDiscrepancy = 1 },
    }, HttpStatusCode.OK);
    var imported = await admin.SendJsonAsync(HttpMethod.Post, "/api/reconciliation/statements", new
    {
        sourceName = (string)statement["sourceName"]!,
        periodStart = today,
        periodEnd = today,
        fileName = (string)statement["fileName"]!,
        csv = (string)statement["csv"]!,
    });
    string reconciliation;
    if (imported.StatusCode == HttpStatusCode.Conflict)
    {
        reconciliation = "today's statement was already imported; skipped";
    }
    else
    {
        var statementId = (string)(await Session.ReadAsync(imported, HttpStatusCode.Created))["id"]!;
        var counts = (await admin.PostJsonAsync($"/api/reconciliation/statements/{statementId}/runs", new { }, HttpStatusCode.Created))["counts"]!;
        reconciliation = string.Join(", ", counts.AsObject().Select(c => $"{c.Key} {c.Value}"));
    }

    var port = baseUrl.IsDefaultPort ? Environment.GetEnvironmentVariable("PAYFLOW_HTTPS_PORT") ?? "8443" : baseUrl.Port.ToString(CultureInfo.InvariantCulture);
    Console.WriteLine($"""

        Demo ready. These are shown once; save them now.

          Merchant         {TradingName} ({merchantId})
          Owner sign-in    {OwnerEmail} / {ownerPassword}   at https://localhost:{port}
          API key          {apiKey}
          Payments         {orders.Length + 3} (success, declined, processor error, pending), 1 idempotent replay
          Refunds          2
          Settlement       {batches.Count} batch(es) paid out at cut-off {cutoff:u}
          Reconciliation   {reconciliation}
          Webhook sink     http://localhost:{Environment.GetEnvironmentVariable("PAYFLOW_SINK_PORT") ?? "8090"} lists the deliveries

        The PlatformAdmin's details: docker compose run --rm secrets show
        """);
    return 0;
}
catch (SeedException e)
{
    Console.Error.WriteLine($"Demo seed failed: {e.Message}");
    return 1;
}

static void Step(string text) => Console.WriteLine($"- {text}");

static string RandomHex(int bytes) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string what)
{
    var deadline = DateTimeOffset.UtcNow + timeout;
    while (!await condition())
    {
        if (DateTimeOffset.UtcNow > deadline)
        {
            throw new SeedException($"Timed out waiting for {what}.");
        }

        await Task.Delay(TimeSpan.FromSeconds(1));
    }
}

/// <summary>Trusts exactly Caddy's local CA (its public chain, from the admin API) for this run.</summary>
static async Task<SslClientAuthenticationOptions> TrustCaddyAsync(string caUrl)
{
    using var http = new HttpClient();
    var pem = await http.GetStringAsync(new Uri(caUrl));
    var chain = new X509Certificate2Collection();
    chain.ImportFromPem(pem);
    var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
    foreach (var certificate in chain)
    {
        (certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData) ? policy.CustomTrustStore : policy.ExtraStore).Add(certificate);
    }

    if (policy.CustomTrustStore.Count == 0)
    {
        throw new SeedException($"No root certificate in {caUrl}.");
    }

    return new SslClientAuthenticationOptions { CertificateChainPolicy = policy };
}

static RestClient MerchantApi(Uri baseUrl, SslClientAuthenticationOptions tls, string apiKey)
{
    var client = new HttpClient(new SocketsHttpHandler { SslOptions = tls }) { BaseAddress = baseUrl };
    client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
    return new RestClient(client);
}

/// <summary>A merchant's server: bearer key, Idempotency-Key on every POST.</summary>
internal sealed class RestClient(HttpClient http) : IDisposable
{
    public async Task<JsonNode> PostAsync(string path, object body, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await http.SendAsync(request);
        return await Session.ReadAsync(response, HttpStatusCode.Created, HttpStatusCode.OK);
    }

    public async Task<JsonNode> GetAsync(string path)
    {
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative));
        return await Session.ReadAsync(response, HttpStatusCode.OK);
    }

    public void Dispose() => http.Dispose();
}

/// <summary>A dashboard session: cookies plus the antiforgery header on every POST.</summary>
internal sealed class Session(HttpClient http, CookieContainer cookies, Uri baseUrl) : IDisposable
{
    public static async Task<Session> AnonymousAsync(Uri baseUrl, SslClientAuthenticationOptions tls)
    {
        var cookies = new CookieContainer();
        var client = new HttpClient(new SocketsHttpHandler { SslOptions = tls, CookieContainer = cookies }) { BaseAddress = baseUrl };
        using (var response = await client.GetAsync(new Uri("/api/auth/antiforgery", UriKind.Relative)))
        {
            response.EnsureSuccessStatusCode();
        }

        return new Session(client, cookies, baseUrl);
    }

    public static async Task<Session> SignInAsync(Uri baseUrl, SslClientAuthenticationOptions tls, string email, string password, string? totpSecret)
    {
        var session = await AnonymousAsync(baseUrl, tls);
        using var login = await session.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { email, password });
        if (login.StatusCode == HttpStatusCode.OK)
        {
            return session;
        }

        if (login.StatusCode != HttpStatusCode.Accepted || totpSecret is null)
        {
            throw new SeedException($"Sign-in as {email} failed: HTTP {(int)login.StatusCode} {await login.Content.ReadAsStringAsync()}");
        }

        // Each code is accepted once; if this step's code was just used elsewhere, the next one works.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(30 - (DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 30) + 1));
                step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
            }

            using var verify = await session.SendJsonAsync(HttpMethod.Post, "/api/auth/mfa/verify", new { code = Totp.Code(totpSecret, step) });
            if (verify.StatusCode == HttpStatusCode.OK)
            {
                return session;
            }
        }

        throw new SeedException($"The authenticator code for {email} was refused. Is admin_totp_secret the admin's current secret?");
    }

    public async Task<JsonNode> GetJsonAsync(string path)
    {
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative));
        return await ReadAsync(response, HttpStatusCode.OK);
    }

    public async Task<JsonNode> PostJsonAsync(string path, object body, HttpStatusCode expected)
    {
        using var response = await SendJsonAsync(HttpMethod.Post, path, body);
        return await ReadAsync(response, expected);
    }

    public async Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        var xsrf = cookies.GetCookies(baseUrl)["XSRF-TOKEN"]?.Value;
        if (xsrf is not null)
        {
            request.Headers.Add("X-XSRF-TOKEN", xsrf);
        }

        return await http.SendAsync(request);
    }

    public static async Task<JsonNode> ReadAsync(HttpResponseMessage response, params HttpStatusCode[] expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (!expected.Contains(response.StatusCode))
        {
            throw new SeedException($"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath} returned HTTP {(int)response.StatusCode}: {text}");
        }

        return string.IsNullOrEmpty(text) ? new JsonObject() : JsonNode.Parse(text)!;
    }

    public void Dispose() => http.Dispose();
}

/// <summary>RFC 6238 time-based codes (SHA-1, 6 digits, 30 s), as authenticator apps compute them.</summary>
internal static class Totp
{
    public static string Code(string base32Secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
#pragma warning disable CA5350 // HMAC-SHA1 is what RFC 6238 and authenticator apps use; HMAC is not affected by SHA-1 collisions.
        var hash = HMACSHA1.HashData(Base32(base32Secret), counter);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    private static byte[] Base32(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.TrimEnd('=').ToUpperInvariant())
        {
            var value = alphabet.IndexOf(c, StringComparison.Ordinal);
            if (value < 0)
            {
                throw new SeedException("admin_totp_secret is not Base32.");
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. bytes];
    }
}

internal sealed class SeedException(string message) : Exception(message);
