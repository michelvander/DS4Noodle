using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DS4Windows.Licensing;

using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
LicenseConfig.PublicKeySpkiBase64 = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
var clock = new Clock();
string Sign(bool offline, string mid = "test", bool trial = false)
{
    var part = B64(JsonSerializer.SerializeToUtf8Bytes(new { v = 1, mid, offline,
        typ = trial ? "trial" : "full", key = offline ? null : "TEST", iat = clock.Now.ToUnixTimeSeconds(),
        exp = trial ? (long?)clock.Now.AddDays(7).ToUnixTimeSeconds() : null }));
    return part + "." + B64(signer.SignData(Encoding.ASCII.GetBytes(part), HashAlgorithmName.SHA256));
}
void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine("OK " + label);
}
var work = Directory.CreateTempSubdirectory("noodle-license-");
try
{
    var api = new FakeApi();
    LicenseManager Open()
    {
        var manager = new LicenseManager(work.FullName, new HttpClient(api), clock);
        manager.Initialize();
        return manager;
    }
    var store = Path.Combine(work.FullName, "license.json");
    var file = Path.Combine(work.FullName, "test.license");
    var lic = Open();
    Check(api.Count == 0 && !lic.CanRun, "primeiro início sem rede");
    api.Body = new { license = Sign(false, trial:true) };
    Check((await lic.StartOrRefreshTrialAsync()).Success, "teste voluntário");
    clock.Now = clock.Now.AddDays(8);
    Check(!lic.CanRun, "teste expirado sem chamada HTTP");
    api.Body = new { license = Sign(false) };
    Check((await lic.ActivateAsync("TEST")).Success, "ativação");
    for (int i=0; i<20; i++) { lic = Open(); await lic.RevalidateAsync(); }
    Check(api.Count == 2 && lic.CanRun, "20 reinícios sem consulta adicional");
    clock.Now = clock.Now.AddDays(90);
    api.Status = HttpStatusCode.ServiceUnavailable;
    await lic.RevalidateAsync();
    lic = Open();
    await lic.RevalidateAsync();
    Check(lic.CanRun && api.Count == 3, "90 dias offline e espera persistida");
    api.Status = HttpStatusCode.OK;
    api.Body = new { status = "invalid" };
    clock.Now = clock.Now.AddDays(1);
    await lic.RevalidateAsync();
    Check(lic.CanRun, "invalid não apaga compra");
    api.Body = new { status = "revoked" };
    clock.Now = clock.Now.AddDays(2);
    await lic.RevalidateAsync();
    Check(!Open().CanRun, "revogação persistida");
    var token = Sign(false);
    File.WriteAllText(store, JsonSerializer.Serialize(new { key = "TEST", fullToken = token }));
    Check(Open().CanRun && !File.ReadAllText(store).Contains(token) && Open().CanRun, "migração v1 e DPAPI");
    File.WriteAllText(file, Sign(true, "outro"));
    Check(!lic.ImportFile(file).Success, "recusa outro PC");
    File.WriteAllText(file, Sign(true));
    Check(lic.ImportFile(file).Success, "importação");
    int count = api.Count;
    clock.Now = clock.Now.AddYears(5);
    lic = Open();
    await lic.RevalidateAsync();
    Check(lic.CanRun && api.Count == count, "cinco anos sem consulta para arquivo offline");
}
finally { work.Delete(true); }

class Clock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}
class FakeApi : HttpMessageHandler
{
    public int Count;
    public object Body;
    public HttpStatusCode Status = HttpStatusCode.OK;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Count++;
        return Task.FromResult(new HttpResponseMessage(Status) { Content = JsonContent.Create(Body) });
    }
}
static class LicenseConfig
{
    public static TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    public static TimeSpan ClockRollbackTolerance = TimeSpan.FromHours(2);
    public static string PublicKeySpkiBase64;
    public const string ServerUrl = "https://test.invalid";
}
static class MachineId { public static string Get() => "test"; }
static class Global { public static string localAppDataPpath => Path.GetTempPath(); public const string exeversion = "test"; }
static class AppLogger { public static void LogToGui(string message, bool _) => Console.WriteLine(message); }
