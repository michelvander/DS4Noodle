/*
This file is part of a modified version of DS4Windows.

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace DS4Windows.Licensing
{
    public enum LicenseStatus
    {
        /// <summary>Nenhuma licença ou teste neste PC.</summary>
        None,
        /// <summary>Período de teste válido.</summary>
        Trial,
        /// <summary>Período de teste vencido.</summary>
        TrialExpired,
        /// <summary>Licença vitalícia ativa.</summary>
        Licensed,
    }

    /// <summary>Resultado de uma chamada ao servidor, já com a mensagem pronta para o usuário.</summary>
    public sealed class LicenseResult
    {
        public bool Success { get; init; }
        /// <summary>Verdadeiro quando o servidor não respondeu (sem internet, timeout, servidor fora do ar).</summary>
        public bool Offline { get; init; }
        public string ErrorCode { get; init; }
        public string Message { get; init; }

        public static LicenseResult Ok() => new() { Success = true };
        public static LicenseResult Fail(string code, string message) => new() { ErrorCode = code, Message = message };
        public static LicenseResult NoConnection() => new()
        {
            Offline = true,
            ErrorCode = "offline",
            Message = "Não foi possível falar com o servidor de licenças. Verifique sua conexão com a internet.",
        };
    }

    /// <summary>
    /// Controla a licença deste PC: teste, ativação, conferência offline da assinatura e
    /// revalidação online (revogação / troca de PC).
    ///
    /// O token vem do servidor como "&lt;payload base64url&gt;.&lt;assinatura base64url&gt;", assinado com ECDSA P-256.
    /// Como o app só tem a chave pública, ninguém consegue fabricar ou editar uma licença.
    /// </summary>
    public sealed class LicenseManager
    {
        public static LicenseManager Instance { get; } = new LicenseManager();

        private readonly HttpClient http;
        private readonly TimeProvider clock;
        private DateTime UtcNow => clock.GetUtcNow().UtcDateTime;
        private static readonly JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly object stateLock = new object();
        private readonly string storePath;
        private int checking;
        private bool migrate;
        public string Notice { get; private set; }
        private StoredLicense stored = new StoredLicense();

        public LicenseStatus Status { get; private set; } = LicenseStatus.None;
        public string MachineIdValue { get; private set; } = string.Empty;
        public string LicenseKey => stored.Key;
        public DateTime? TrialExpiresUtc { get; private set; }

        /// <summary>Verdadeiro quando o mapeamento do controle pode rodar.</summary>
        public bool CanRun => Status == LicenseStatus.Licensed || (Status == LicenseStatus.Trial && TrialExpiresUtc > UtcNow);

        /// <summary>Disparado (em qualquer thread) sempre que o status muda.</summary>
        public event EventHandler StatusChanged;

        private LicenseManager() : this(Global.localAppDataPpath,
            new HttpClient { Timeout = LicenseConfig.RequestTimeout }, TimeProvider.System) { }

        internal LicenseManager(string directory, HttpClient client, TimeProvider time)
        {
            storePath = Path.Combine(directory, "license.json");
            http = client;
            clock = time;
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"DS4Noodle/{Global.exeversion}");
        }

        public string TrialTimeLeftText
        {
            get
            {
                if (TrialExpiresUtc is not DateTime exp) return string.Empty;
                TimeSpan left = exp - UtcNow;
                if (left <= TimeSpan.Zero) return "terminou";
                if (left.TotalDays >= 1)
                {
                    int days = (int)Math.Ceiling(left.TotalDays);
                    return days == 1 ? "1 dia restante" : $"{days} dias restantes";
                }
                int hours = Math.Max(1, (int)Math.Ceiling(left.TotalHours));
                return hours == 1 ? "1 hora restante" : $"{hours} horas restantes";
            }
        }

        // ------------------------------------------------------------------ estado local

        /// <summary>Calcula o Machine ID e carrega a licença salva. Não acessa a rede.</summary>
        public void Initialize()
        {
            MachineIdValue = MachineId.Get();
            lock (stateLock)
            {
                stored = LoadStore();
                Notice = stored.Reason;
            }
            Evaluate();
        }

        /// <summary>Recalcula o status a partir do que está salvo (sem rede). Útil num timer para vencer o teste.</summary>
        public void Evaluate()
        {
            LicenseStatus newStatus;
            DateTime? trialExp = null;

            lock (stateLock)
            {
                DateTime now = UtcNow;
                bool clockWentBack = stored.LastSeenUtc is DateTime last &&
                    now < last - LicenseConfig.ClockRollbackTolerance;

                TokenPayload full = VerifyToken(stored.FullToken);
                TokenPayload trial = VerifyToken(stored.TrialToken);

                if (full != null && full.Typ == "full")
                {
                    newStatus = LicenseStatus.Licensed;
                }
                else if (trial != null && trial.Typ == "trial" && trial.Exp.HasValue)
                {
                    trialExp = DateTimeOffset.FromUnixTimeSeconds(trial.Exp.Value).UtcDateTime;
                    newStatus = trialExp > now && !clockWentBack ? LicenseStatus.Trial : LicenseStatus.TrialExpired;
                }
                else
                {
                    newStatus = stored.TrialExpired ? LicenseStatus.TrialExpired : LicenseStatus.None;
                }

                if (newStatus == LicenseStatus.Licensed && stored.NextCheckUtc == null && !full.Offline)
                {
                    stored.NextCheckUtc = now.AddDays(Random.Shared.Next(1, 31));
                    SaveStore();
                }
                else if (newStatus != LicenseStatus.Licensed && trial != null && !clockWentBack && (stored.LastSeenUtc is null || now > stored.LastSeenUtc))
                {
                    stored.LastSeenUtc = now;
                    SaveStore();
                }
                else if (migrate) SaveStore();
                SetStatus(newStatus, trialExp);
            }
        }

        private void SetStatus(LicenseStatus status, DateTime? trialExp)
        {
            bool changed = status != Status || trialExp != TrialExpiresUtc;
            Status = status;
            TrialExpiresUtc = trialExp;
            if (changed)
            {
                StatusChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Confere assinatura e Machine ID. Retorna null se o token não for válido para este PC.
        /// </summary>
        private TokenPayload VerifyToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            string[] parts = token.Split('.');
            if (parts.Length != 2) return null;

            try
            {
                using ECDsa ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(LicenseConfig.PublicKeySpkiBase64), out _);
                bool valid = ecdsa.VerifyData(
                    Encoding.ASCII.GetBytes(parts[0]),
                    Base64UrlDecode(parts[1]),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
                if (!valid) return null;

                TokenPayload payload = JsonSerializer.Deserialize<TokenPayload>(Base64UrlDecode(parts[0]), jsonOptions);
                if (payload == null || payload.V != 1) return null;
                if (!string.Equals(payload.Mid, MachineIdValue, StringComparison.Ordinal)) return null;
                return payload;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static byte[] Base64UrlDecode(string s)
        {
            string b64 = s.Replace('-', '+').Replace('_', '/');
            switch (b64.Length % 4)
            {
                case 2: b64 += "=="; break;
                case 3: b64 += "="; break;
            }
            return Convert.FromBase64String(b64);
        }

        // ------------------------------------------------------------------ chamadas ao servidor

        /// <summary>
        /// Inicia o teste (primeira vez) ou atualiza o token de teste (o servidor pode ter estendido ou zerado).
        /// Não faz nada se já houver licença vitalícia.
        /// </summary>
        public async Task<LicenseResult> StartOrRefreshTrialAsync(CancellationToken ct = default)
        {
            if (Status == LicenseStatus.Licensed) return LicenseResult.Ok();

            ApiResponse resp = await PostAsync("/api/trial", new { machineId = MachineIdValue, appVersion = Global.exeversion }, ct);
            if (ct.IsCancellationRequested || resp == null) return LicenseResult.NoConnection();

            if (resp.IsSuccess && !string.IsNullOrEmpty(resp.Body.License))
            {
                var token = VerifyToken(resp.Body.License);
                if (token?.Typ != "trial" || token.Exp == null)
                    return LicenseResult.Fail("invalid_response", "Teste inválido para este PC.");
                lock (stateLock)
                {
                    var old = stored;
                    stored = new StoredLicense {
                        FullToken = old.FullToken, Key = old.Key, NextCheckUtc = old.NextCheckUtc,
                        Failures = old.Failures, Reason = old.Reason, TrialToken = resp.Body.License
                    };
                    stored.TrialExpired = false;
                    stored.LastSeenUtc = DateTimeOffset.FromUnixTimeSeconds(token.Iat).UtcDateTime;
                    if (!SaveStore()) { stored = old; return SaveFailed(); }
                }
                Evaluate();
                return Status == LicenseStatus.Trial
                    ? LicenseResult.Ok()
                    : LicenseResult.Fail("invalid_response", "O servidor respondeu com uma licença de teste inválida.");
            }

            if (resp.Body?.Error == "trial_expired")
            {
                lock (stateLock)
                {
                    stored.TrialToken = null;
                    stored.TrialExpired = true;
                    SaveStore();
                }
                Evaluate();
            }

            return LicenseResult.Fail(resp.Body?.Error ?? "server_error", resp.Body?.Message ?? "Erro no servidor de licenças.");
        }

        /// <summary>Ativa a chave neste PC.</summary>
        public Task<LicenseResult> ActivateAsync(string key, CancellationToken ct = default)
            => ActivateCoreAsync("/api/activate", key, ct);

        /// <summary>
        /// Move para este PC uma chave que está ativada em outro computador (o servidor limita as trocas).
        /// O PC antigo perde a licença na próxima validação.
        /// </summary>
        public Task<LicenseResult> TransferAsync(string key, CancellationToken ct = default, string code = null)
            => ActivateCoreAsync("/api/transfer", key, ct, code);

        private async Task<LicenseResult> ActivateCoreAsync(string path, string key, CancellationToken ct, string code = null)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return LicenseResult.Fail("invalid_key", "Digite a chave de ativação.");
            }

            ApiResponse resp = await PostAsync(path,
                new { key = key.Trim(), code, machineId = MachineIdValue, appVersion = Global.exeversion }, ct);
            if (ct.IsCancellationRequested || resp == null) return LicenseResult.NoConnection();

            if (resp.IsSuccess && !string.IsNullOrEmpty(resp.Body.License))
            {
                return InstallFull(resp.Body.License, false);
            }
            return LicenseResult.Fail(resp.Body?.Error ?? "server_error", resp.Body?.Message ?? "Erro no servidor de licenças.");
        }

        public LicenseResult ImportFile(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > 8192) return LicenseResult.Fail("size", "Arquivo de licença muito grande.");
                using var reader = new StreamReader(stream);
                return InstallFull(reader.ReadToEnd().Trim(), true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return LicenseResult.Fail("read", "Não foi possível ler o arquivo de licença.");
            }
        }

        private static LicenseResult SaveFailed() => LicenseResult.Fail("save",
            "Não foi possível salvar a ativação. Verifique as permissões da pasta local e tente de novo.");

        private LicenseResult InstallFull(string token, bool offline)
        {
            var payload = VerifyToken(token);
            if (payload?.Typ != "full" || payload.Exp != null || payload.Offline != offline ||
                (!offline && string.IsNullOrWhiteSpace(payload.Key)))
                return LicenseResult.Fail("invalid_response", "Licença inválida ou emitida para outro PC.");
            lock (stateLock)
            {
                var old = stored;
                stored = new StoredLicense {
                    FullToken = token, Key = payload.Key, TrialToken = old.TrialToken,
                    TrialExpired = old.TrialExpired, LastSeenUtc = old.LastSeenUtc,
                    NextCheckUtc = offline ? null : UtcNow.AddDays(30)
                };
                if (!SaveStore())
                {
                    stored = old;
                    return SaveFailed();
                }
                Notice = null;
                Evaluate();
            }
            return LicenseResult.Ok();
        }

        // A data agenda uma consulta, nunca o vencimento de uma compra.
        public async Task RevalidateAsync(CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref checking, 1) != 0) return;
            try
            {
                string key, token;
                lock (stateLock)
                {
                    if (Status != LicenseStatus.Licensed || stored.NextCheckUtc is not DateTime due ||
                        due > UtcNow || VerifyToken(stored.FullToken)?.Offline != false) return;
                    key = stored.Key;
                    token = stored.FullToken;
                }
                var resp = await PostAsync("/api/validate",
                    new { key, machineId = MachineIdValue, appVersion = Global.exeversion }, ct);
                lock (stateLock)
                {
                    if (ct.IsCancellationRequested || stored.FullToken != token) return;
                    string status = resp?.IsSuccess == true ? resp.Body?.Status : null;
                    if (status is "revoked" or "machine_mismatch")
                    {
                        stored.Key = stored.FullToken = null;
                        stored.NextCheckUtc = null;
                        stored.Reason = Notice = status == "revoked" ? "Chave revogada." : "Chave vinculada a outro PC.";
                    }
                    else if (status == "active")
                    {
                        stored.Failures = 0;
                        stored.NextCheckUtc = UtcNow.AddDays(30);
                    }
                    else
                    {
                        stored.Failures = Math.Min(stored.Failures + 1, 3);
                        int hours = stored.Failures switch { 1 => 6, 2 => 24, _ => 168 };
                        stored.NextCheckUtc = UtcNow.AddHours(hours).AddMinutes(Random.Shared.Next(30));
                    }
                    SaveStore();
                    Evaluate();
                }
            }
            finally { Interlocked.Exchange(ref checking, 0); }
        }

        /// <summary>Remove a licença vitalícia deste PC (o teste, se houver, continua registrado).</summary>
        public void RemoveLicense()
        {
            lock (stateLock)
            {
                stored.Key = null;
                stored.FullToken = null;
                SaveStore();
            }
            Evaluate();
        }

        private async Task<ApiResponse> PostAsync(string path, object body, CancellationToken ct)
        {
            try
            {
                using HttpResponseMessage res = await http.PostAsJsonAsync(LicenseConfig.ServerUrl + path, body, jsonOptions, ct);
                ApiBody parsed = null;
                try
                {
                    parsed = await res.Content.ReadFromJsonAsync<ApiBody>(jsonOptions, ct);
                }
                catch (Exception) { }

                // Respostas 5xx, sem JSON ou de erro sem o nosso código (proxy, servidor fora do ar,
                // URL errada — o Railway responde 404 "Application not found") contam como "sem conexão".
                if ((int)res.StatusCode >= 500 || parsed == null ||
                    (!res.IsSuccessStatusCode && string.IsNullOrEmpty(parsed.Error)))
                {
                    return null;
                }

                return new ApiResponse { IsSuccess = res.IsSuccessStatusCode, Body = parsed };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                return null;
            }
        }

        // ------------------------------------------------------------------ armazenamento

        private StoredLicense LoadStore()
        {
            try
            {
                if (File.Exists(storePath))
                {
                    byte[] bytes = File.ReadAllBytes(storePath);
                    migrate = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith("{");
                    if (migrate && bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[3..];
                    if (!migrate) bytes = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
                    return JsonSerializer.Deserialize<StoredLicense>(bytes, jsonOptions)
                        ?? new StoredLicense();
                }
            }
            catch (Exception)
            {
                // Arquivo corrompido: começa do zero (o servidor devolve o mesmo teste/licença).
            }
            return new StoredLicense();
        }

        private bool SaveStore()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(storePath));
                string tmp = storePath + ".tmp";
                File.WriteAllBytes(tmp, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(stored, jsonOptions),
                    null, DataProtectionScope.CurrentUser));
                File.Move(tmp, storePath, overwrite: true);
                migrate = false;
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui($"Não foi possível salvar a licença: {ex.Message}", true);
                return false;
            }
        }

        // ------------------------------------------------------------------ DTOs

        private sealed class StoredLicense
        {
            public string Key { get; set; }
            public DateTime? NextCheckUtc { get; set; }
            public string Reason { get; set; }
            public int Failures { get; set; }
            public string FullToken { get; set; }
            public string TrialToken { get; set; }
            public bool TrialExpired { get; set; }
            public DateTime? LastSeenUtc { get; set; }
        }

        private sealed class TokenPayload
        {
            public bool Offline { get; set; }
            public int V { get; set; }
            public string Typ { get; set; }
            public string Key { get; set; }
            public string Mid { get; set; }
            public long Iat { get; set; }
            public long? Exp { get; set; }
        }

        private sealed class ApiBody
        {
            public string Status { get; set; }
            public string License { get; set; }
            public string Error { get; set; }
            public string Message { get; set; }
        }

        private sealed class ApiResponse
        {
            public bool IsSuccess { get; init; }
            public ApiBody Body { get; init; }
        }
    }
}
