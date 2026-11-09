using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AshtavinayakAPP.Models;
using Jose;

namespace AshtavinayakAPP.Services.PayGlocal
{
    /// <summary>
    /// Handles PayGlocal PayCollect payment initiation.
    ///
    /// PayGlocal uses a two-layer token scheme per request:
    ///   1. JWE  — JSON payload encrypted with PayGlocal's RSA public key  → becomes request BODY
    ///   2. JWS  — JWE string signed with merchant's RSA private key        → goes in x-gl-token-external header
    ///
    /// Required config keys (set via Azure env vars in production):
    ///   PayGlocal__MerchantId          → PayGlocal:MerchantId
    ///   PayGlocal__PrivateKeyId        → PayGlocal:PrivateKeyId
    ///   PayGlocal__BaseUrl             → PayGlocal:BaseUrl
    ///   PayGlocal__CallbackUrl         → PayGlocal:CallbackUrl
    ///   PayGlocal__MerchantPrivateKeyPath  → path to merchant RSA private key PEM
    ///   PayGlocal__PayGlocalPublicKeyPath  → path to PayGlocal RSA public key PEM
    /// </summary>
    public class PayGlocalService : IPayGlocalService
    {
        private readonly HttpClient _httpClient;
        private readonly IConfiguration _config;
        private readonly ILogger<PayGlocalService> _logger;

        public PayGlocalService(HttpClient httpClient, IConfiguration config,
            ILogger<PayGlocalService> logger)
        {
            _httpClient = httpClient;
            _config     = config;
            _logger     = logger;
        }

        public async Task<(bool Success, string Message, object Data)> InitiatePaymentAsync(
            PayGlocalRequestModel request)
        {
            try
            {
                // ── Config ────────────────────────────────────────────────────────────
                var merchantId     = _config["PayGlocal:MerchantId"]!;
                var privateKeyId   = _config["PayGlocal:PrivateKeyId"]!;
                var baseUrl        = _config["PayGlocal:BaseUrl"]!;
                var callbackUrl    = _config["PayGlocal:CallbackUrl"]!;

                var privateKeyPath = _config["PayGlocal:MerchantPrivateKeyPath"]!;
                var pgPublicPath   = _config["PayGlocal:PayGlocalPublicKeyPath"]!;

                var privateKeyPem  = await File.ReadAllTextAsync(privateKeyPath);
                var pgPublicKeyPem = await File.ReadAllTextAsync(pgPublicPath);

                // ── Build unique merchantTxnId (alphanumeric, 4-50 chars) ─────────────
                var merchantTxnId = $"TXN{DateTime.UtcNow:yyyyMMddHHmmssfff}{request.UserId ?? 0}";

                // ── Request payload ───────────────────────────────────────────────────
                var payload = new
                {
                    merchantUniqueId    = merchantTxnId,
                    merchantTxnId       = merchantTxnId,
                    paymentData         = new
                    {
                        totalAmount  = request.Amount.ToString("0.00"),
                        txnCurrency  = "INR",
                        billingData  = new
                        {
                            firstName      = request.FirstName ?? "Customer",
                            lastName       = request.LastName  ?? "User",
                            emailId        = request.Email     ?? "customer@example.com",
                            addressCountry = "IND"
                        }
                    },
                    merchantCallbackURL = callbackUrl
                };

                var jsonPayload = JsonSerializer.Serialize(payload);
                _logger.LogInformation(
                    "PayGlocal InitiatePayment: MerchantTxnId={TxnId} Amount={Amount}",
                    merchantTxnId, request.Amount);

                // ── Step 1: JWE — encrypt JSON using PayGlocal's public key ───────────
                using var encRsa = RSA.Create();
                encRsa.ImportFromPem(pgPublicKeyPem);
                var jweToken = JWT.Encode(
                    jsonPayload,
                    encRsa,
                    JweAlgorithm.RSA_OAEP,
                    JweEncryption.A128CBC_HS256);

                // ── Step 2: JWS — sign JWE using merchant's private key ───────────────
                using var signRsa = RSA.Create();
                signRsa.ImportFromPem(privateKeyPem);
                var jwsHeaders = new Dictionary<string, object>
                {
                    { "kid", privateKeyId },
                    { "iss", merchantId  }
                };
                var jwsToken = JWT.Encode(jweToken, signRsa, JwsAlgorithm.RS256, jwsHeaders);

                // ── Step 3: POST to PayGlocal ─────────────────────────────────────────
                var httpReq = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{baseUrl}/gl/v1/payments/initiate/paycollect");

                httpReq.Headers.Add("x-gl-merchantid",    merchantId);
                httpReq.Headers.Add("x-gl-kid",           privateKeyId);
                httpReq.Headers.Add("x-gl-token-external", jwsToken);
                // Body = JWE token as text/plain (PayGlocal requirement)
                httpReq.Content = new StringContent(jweToken, Encoding.UTF8, "text/plain");

                var response     = await _httpClient.SendAsync(httpReq);
                var responseBody = await response.Content.ReadAsStringAsync();

                _logger.LogInformation(
                    "PayGlocal response: Status={Status} Body={Body}",
                    (int)response.StatusCode, responseBody);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError(
                        "PayGlocal initiate failed: {Status} {Body}",
                        (int)response.StatusCode, responseBody);
                    return (false, $"Payment initiation failed. Please try again.", null);
                }

                // ── Step 4: Parse response ────────────────────────────────────────────
                var result = JsonSerializer.Deserialize<JsonElement>(responseBody);

                string? gid         = result.TryGetProperty("gid",         out var gEl)  ? gEl.GetString()  : null;
                string? redirectUrl = result.TryGetProperty("redirectUrl",  out var rEl)  ? rEl.GetString()  : null;
                string? status      = result.TryGetProperty("status",       out var sEl)  ? sEl.GetString()  : null;

                return (true, "Payment initiated successfully", new
                {
                    Gid           = gid,
                    RedirectUrl   = redirectUrl,
                    Status        = status,
                    MerchantTxnId = merchantTxnId
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PayGlocal InitiatePaymentAsync exception");
                return (false, "Payment initiation error. Please try again.", null);
            }
        }
    }
}

