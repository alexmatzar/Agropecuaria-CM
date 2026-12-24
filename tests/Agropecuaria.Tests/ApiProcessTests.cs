using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agropecuaria.Contracts;
using Agropecuaria.Application;
using Agropecuaria.Infrastructure;
using System.Security.Cryptography;
using Xunit;

namespace Agropecuaria.Tests;

// Real process/HTTP/SQLite test. Uses isolated data; never reads the developer's local.db.
public sealed class ApiProcessTests
{
    private readonly int apiPort = FreePort();
    private readonly int receiverPort = FreePort();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> errors = new();
    private const string Master = "HTTP test master passphrase only";
    private const string AdminPassword = "HTTP administrator password 123!";
    [Fact]
    public async Task RealApiSurvivesReceiverOutageAndRestartThenDrainsOutbox()
    {
        var root = FindRoot();
        var workspace = Path.Combine(Path.GetTempPath(), "agropecuaria-http-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        Process? api = null; Process? receiver = null;
        try
        {
            using (var init = Start(root, workspace, false, "--init-dev"))
            {
                await WaitForExit(init); Assert.Equal(0, init.ExitCode);
            }
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(workspace, ".data", "development.json")));
            Provision(workspace, settings);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{apiPort}/"), Timeout = TimeSpan.FromSeconds(2) };
            using var remote = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{receiverPort}/"), Timeout = TimeSpan.FromSeconds(2) };
            remote.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.RootElement.GetProperty("Sync").GetProperty("AccessToken").GetString());
            api = Start(root, workspace, false);
            await WaitUntil(async () => (await http.GetAsync("health")).IsSuccessStatusCode);
            using var login = await http.PostAsJsonAsync("api/auth/login", new LoginRequest("owner", AdminPassword));
            login.EnsureSuccessStatusCode();
            var session = (await login.Content.ReadFromJsonAsync<LoginResult>())!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            using (var unauthorized = new HttpClient { BaseAddress = http.BaseAddress })
                Assert.Equal(HttpStatusCode.Unauthorized, (await unauthorized.GetAsync("api/products")).StatusCode);

            var productId = Guid.NewGuid();
            using var product = await http.PostAsJsonAsync("api/products", new CreateProductRequest(Guid.NewGuid(), productId,
                "Prueba HTTP", "Weight", "Quintal", 5, [new("Pound", 500)]));
            product.EnsureSuccessStatusCode();
            var shift = new OpenShiftRequest(Guid.NewGuid(), 5000);
            (await http.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
            var sale = new CreateSaleRequest(Guid.NewGuid(), [new(productId, "Pound", 18)], shift.OperationId, new(10000));
            using var response = await http.PostAsJsonAsync("api/sales", sale); response.EnsureSuccessStatusCode();
            var receipt = await response.Content.ReadFromJsonAsync<SaleResult>(); Assert.NotNull(receipt);
            var stock = await http.GetFromJsonAsync<List<ProductView>>("api/products");
            Assert.Equal(482_000_000, Assert.Single(stock!).StockBase);
            await WaitUntil(async () => (await http.GetFromJsonAsync<SyncStatus>("api/sync/status"))!.State == "Offline");

            Stop(api); api.Dispose(); api = Start(root, workspace, false);
            await WaitUntil(async () => (await http.GetAsync("health")).IsSuccessStatusCode);
            var pending = await http.GetFromJsonAsync<SyncStatus>("api/sync/status"); Assert.Equal(3, pending!.PendingCount);
            using var replay = await http.PostAsJsonAsync("api/sales", sale); replay.EnsureSuccessStatusCode();
            Assert.Equal(receipt, await replay.Content.ReadFromJsonAsync<SaleResult>());

            receiver = Start(root, workspace, true);
            await WaitUntil(async () => (await remote.GetAsync("health")).IsSuccessStatusCode);
            await WaitUntil(async () =>
            {
                var status = await http.GetFromJsonAsync<SyncStatus>("api/sync/status");
                return status!.PendingCount == 0 && status.State == "UpToDate";
            });
            using var remoteHealth = await remote.GetFromJsonAsync<JsonDocument>("health");
            Assert.Equal(3, remoteHealth!.RootElement.GetProperty("events").GetInt64());
        }
        finally
        {
            if (receiver != null) { Stop(receiver); receiver.Dispose(); }
            if (api != null) { Stop(api); api.Dispose(); }
            Directory.Delete(workspace, true);
        }
    }

    [Fact]
    public async Task RestRolesTemporaryPasswordsAndRevocationWorkWithoutAnyFrontend()
    {
        var root = FindRoot(); var workspace = Path.Combine(Path.GetTempPath(), "agropecuaria-roles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace); Process? api = null;
        try
        {
            using (var init = Start(root, workspace, false, "--init-dev")) { await WaitForExit(init); Assert.Equal(0, init.ExitCode); }
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(workspace, ".data", "development.json")));
            Provision(workspace, settings); api = Start(root, workspace, false);
            using var admin = Client(); await WaitUntil(async () => (await admin.GetAsync("health")).IsSuccessStatusCode);
            using var anonymous = Client();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/admin/users")).StatusCode);
            anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.RootElement.GetProperty("LocalApi").GetProperty("AccessToken").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/products")).StatusCode);
            await Login(admin, "owner", AdminPassword);
            var me = await admin.GetFromJsonAsync<UserView>("api/auth/me");
            var lastAdmin = await admin.PatchAsJsonAsync($"api/admin/users/{me!.Id}", new UpdateUserRequest("Viewer", true));
            Assert.Equal(HttpStatusCode.Conflict, lastAdmin.StatusCode);
            var productId = Guid.NewGuid();
            using var product = await admin.PostAsJsonAsync("api/products", new CreateProductRequest(Guid.NewGuid(), productId,
                "Product", "Count", "Piece", 10, [new("Piece", 100)])); product.EnsureSuccessStatusCode();
            var imagePath = $"api/admin/products/{productId}/image?operationId={Guid.NewGuid()}";
            var viewImage = $"api/products/{productId}/image";
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(viewImage)).StatusCode);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await admin.PutAsync(imagePath, new StringContent("invalid"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync(imagePath, ProductImageTests.Body([1, 2, 3]))).StatusCode);
            using var photo = ProductImageTests.Body(ProductImageTests.Sample(width: 600, height: 400, noise: true));
            Assert.True(photo.Headers.ContentLength > 256 * 1024);
            (await admin.PutAsync(imagePath, photo)).EnsureSuccessStatusCode();
            (await admin.PutAsync(imagePath, photo)).EnsureSuccessStatusCode();
            Assert.Equal(1, (await admin.GetFromJsonAsync<ImageTransferStatus>("api/admin/images/status"))!.PendingUploads);
            using var create = await admin.PostAsJsonAsync("api/admin/users", new CreateUserRequest("cashier", "Cashier", "Cashier", AdminPassword));
            create.EnsureSuccessStatusCode(); var user = (await create.Content.ReadFromJsonAsync<UserView>())!;
            using var cashier = Client(); await Login(cashier, "cashier", AdminPassword);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("api/products")).StatusCode);
            const string changedPassword = "The cashier personal password 456!";
            using var change = await cashier.PostAsJsonAsync("api/auth/password", new ChangePasswordRequest(AdminPassword, changedPassword));
            Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await cashier.GetAsync("api/auth/me")).StatusCode);
            await Login(cashier, "cashier", changedPassword);
            Assert.Equal(HttpStatusCode.OK, (await cashier.GetAsync("api/products")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PutAsync(imagePath, photo)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.DeleteAsync(imagePath)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("api/admin/images/status")).StatusCode);
            using var displayed = await cashier.GetAsync(viewImage);
            displayed.EnsureSuccessStatusCode();
            Assert.Equal("image/webp", displayed.Content.Headers.ContentType!.MediaType);
            Assert.InRange((await displayed.Content.ReadAsByteArrayAsync()).Length, 1, 160 * 1024);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("api/admin/backups/status")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsync("api/admin/backups", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("api/admin/recovery")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("api/admin/users")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync("api/admin/users", new CreateUserRequest("attacker", "Attacker", "Admin", changedPassword))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PatchAsJsonAsync($"api/admin/users/{user.Id}", new UpdateUserRequest("Admin", true))).StatusCode);
            var purchase = new InventoryRequest(Guid.NewGuid(), "Purchase", [new(productId, "Piece", 3, 75)], "Finca", "F-42");
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync("api/admin/inventory", purchase)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("api/admin/inventory")).StatusCode);
            (await admin.PostAsJsonAsync("api/admin/inventory", purchase)).EnsureSuccessStatusCode();
            var history = await admin.GetFromJsonAsync<List<InventoryDocument>>("api/admin/inventory");
            Assert.Equal(225, Assert.Single(history!).TotalCostMinor);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("api/admin/inventory",
                purchase with { OperationId = Guid.NewGuid() })).StatusCode);
            var shift = new OpenShiftRequest(Guid.NewGuid(), 0);
            Assert.Equal(HttpStatusCode.BadRequest, (await cashier.PostAsJsonAsync("api/cash/open", new { shift.OperationId })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await cashier.PostAsJsonAsync("api/cash/open",
                new { shift.OperationId, shift.OpeningMinor, CashierId = Guid.NewGuid() })).StatusCode);
            (await cashier.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.BadRequest, (await cashier.PostAsJsonAsync("api/cash/close",
                new { OperationId = Guid.NewGuid(), ShiftId = shift.OperationId, ExpectedRevision = 1 })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync("api/cash/movements",
                new CashMovementRequest(Guid.NewGuid(), shift.OperationId, 1, "Deposit", 500, "Fondo"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await cashier.PostAsJsonAsync("api/sales",
                new { OperationId = Guid.NewGuid(), Lines = new[] { new SaleLineInput(productId, "Piece", 1) } })).StatusCode);
            using var sale = await cashier.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(productId, "Piece", 1)], shift.OperationId, new(100)));
            sale.EnsureSuccessStatusCode();
            var saved = (await sale.Content.ReadFromJsonAsync<SaleResult>())!;
            var adjustment = new SaleAdjustmentRequest(Guid.NewGuid(), shift.OperationId, 2, "Error al cobrar", new(100));
            var path = $"api/admin/sales/{saved.SaleId}";
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync(path + "/void", adjustment)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync(path + "/returns", adjustment)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync("api/sales/quote",
                new QuoteSaleRequest([new(productId, "Piece", 1)], new("Rebaja", new(1))))).StatusCode);
            (await admin.PostAsJsonAsync(path + "/void", adjustment)).EnsureSuccessStatusCode();
            Assert.True((await admin.GetFromJsonAsync<SaleDetails>(path))!.Voided);
            using var auditResponse = await admin.GetAsync("api/admin/audit"); auditResponse.EnsureSuccessStatusCode();
            var audit = (await auditResponse.Content.ReadFromJsonAsync<List<AuditView>>())!;
            Assert.Contains(audit, e => e.Action == "SalePaid" && e.ActorId == user.Id);
            using var update = await admin.PatchAsJsonAsync($"api/admin/users/{user.Id}", new UpdateUserRequest("Viewer", true)); update.EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Unauthorized, (await cashier.GetAsync("api/products")).StatusCode);
            await Login(cashier, "cashier", changedPassword);
            Assert.Equal(HttpStatusCode.OK, (await cashier.GetAsync("api/products")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.GetAsync("api/cash/shifts")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashier.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(productId, "Piece", 1)], shift.OperationId, new(100)))).StatusCode);
            using var reset = await admin.PostAsJsonAsync($"api/admin/users/{user.Id}/reset-password", new ResetPasswordRequest(AdminPassword)); reset.EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Unauthorized, (await cashier.GetAsync("api/auth/me")).StatusCode);
            using var logout = await admin.PostAsync("api/auth/logout", null); Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("api/admin/users")).StatusCode);
        }
        finally { if (api != null) { Stop(api); api.Dispose(); } Directory.Delete(workspace, true); }
    }

    private HttpClient Client() => new() { BaseAddress = new Uri($"http://127.0.0.1:{apiPort}/"), Timeout = TimeSpan.FromSeconds(5) };
    private static async Task Login(HttpClient client, string username, string password)
    {
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(username, password)); response.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await response.Content.ReadFromJsonAsync<LoginResult>())!.AccessToken);
    }
    private static void Provision(string workspace, JsonDocument settings)
    {
        var key = KeyVault.Create(Path.Combine(workspace, ".data", "security", "keyring.json"), Path.Combine(workspace, "recovery.key"), Master);
        try
        {
            var store = new SqlitePosStore(Path.Combine(workspace, ".data", "local.secure.db"),
                settings.RootElement.GetProperty("Installation").Deserialize<InstallationIdentity>()!, key);
            store.Initialize(); store.BootstrapAdministrator("owner", "Owner", AdminPassword);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    [Fact]
    public async Task ProductionHostRefusesUnencryptedDevelopmentAdapter()
    {
        var root = FindRoot();
        using var process = Start(root, Path.GetTempPath(), false, environment: "Production");
        await WaitForExit(process); Assert.NotEqual(0, process.ExitCode); process.WaitForExit(); // Drains the redirected output.
        Assert.Contains("Production bloqueado", string.Join('\n', errors));
    }

    [Theory]
    [InlineData("Production", "http://127.0.0.1:1/", "despliegue real bloqueado")]
    [InlineData("Staging", "http://127.0.0.1:1/", "despliegue real bloqueado")]
    [InlineData("Development", "https://project.example/", "loopback")]
    public async Task CentralApiRefusesARealDeploymentAndARemoteSupabase(string environment, string supabase, string reason)
    {
        using var process = Start(FindRoot(), Path.GetTempPath(), false, environment: environment, supabase: supabase);
        await WaitForExit(process); Assert.NotEqual(0, process.ExitCode); process.WaitForExit();
        Assert.Contains(reason, string.Join('\n', errors));
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Agropecuaria.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("No se encuentra la raíz del proyecto.");
    }
    private Process Start(string root, string workspace, bool receiver, string? argument = null, string environment = "Development", string? supabase = null)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var relativePath = supabase != null ? $"src/Agropecuaria.Cloud.Api/bin/{configuration}/net10.0/Agropecuaria.Cloud.Api.dll" : receiver
            ? $"tools/Agropecuaria.SyncReceiver.Dev/bin/{configuration}/net10.0/Agropecuaria.SyncReceiver.Dev.dll"
            : $"src/Agropecuaria.LocalApi/bin/{configuration}/net10.0/Agropecuaria.LocalApi.dll";
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(Path.Combine(root, relativePath));
        if (argument != null) info.ArgumentList.Add(argument);
        info.Environment["AGROPECUARIA_WORKSPACE"] = workspace;
        info.Environment["AGROPECUARIA_MASTER_PASSWORD"] = Master;
        info.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        if (supabase != null) info.Environment["Supabase__Url"] = supabase;
        info.Environment["Identity__Mode"] = "LocalDevelopment";
        info.Environment["Identity__AllowLegacyLocalForTests"] = "true";
        info.Environment["Sync__Enabled"] = "true";
        info.Environment["LocalApi__Port"] = apiPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["SyncReceiver__Port"] = receiverPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["Sync__Endpoint"] = $"http://127.0.0.1:{receiverPort}/sync/events";
        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, _) => { }; process.ErrorDataReceived += (_, e) => { if (e.Data != null) errors.Enqueue(e.Data); };
        process.BeginOutputReadLine(); process.BeginErrorReadLine(); return process;
    }
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    private static void Stop(Process process)
    {
        if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
    }
    private static async Task WaitForExit(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            Stop(process);
            Assert.Fail("El proceso no terminó en 15 segundos.");
        }
    }
    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            try { if (await condition()) return; }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) { }
            await Task.Delay(200);
        }
        Assert.Fail("El servicio no alcanzó el estado esperado antes del límite.");
    }
}
