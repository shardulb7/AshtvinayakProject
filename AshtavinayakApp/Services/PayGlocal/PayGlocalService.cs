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
    /// Implementation mirrors the official PayGlocal Python SDK (jwt_helper.py):
    ///   1. JWE  — encrypt JSON payload with PayGlocal RSA public key
    ///             alg=RSA_OAEP_256, enc=A128CBC_HS256
    ///             JWE headers: kid (glocal public key kid), iat, exp, issued-by, is-digested
    ///   2. JWS  — sign SHA-256 digest of JWE with merchant RSA private key
    ///             alg=RS256
    ///             JWS headers: kid, x-gl-merchantId, x-gl-enc, issued-by, is-digested
    ///             JWS claimset: digest (base64 SHA-256 of JWE), digestAlgorithm, iat, exp
    ///   3. POST — body=JWE (text/plain), header x-gl-token-external=JWS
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
                var publicKeyId    = _config["PayGlocal:PublicKeyId"]!;
                var baseUrl        = _config["PayGlocal:BaseUrl"]!;
                var callbackUrl    = _config["PayGlocal:CallbackUrl"]!;

                var privateKeyPath = _config["PayGlocal:MerchantPrivateKeyPath"]!;
                var pgPublicPath   = _config["PayGlocal:PayGlocalPublicKeyPath"]!;

                var privateKeyPem  = await File.ReadAllTextAsync(privateKeyPath);
                var pgPublicKeyPem = await File.ReadAllTextAsync(pgPublicPath);

                // ── Build unique merchantTxnId ─────────────────────────────────────────
                var merchantTxnId = $"TXN{DateTime.UtcNow:yyyyMMddHHmmssfff}{request.UserId ?? 0}";

                // ── Request payload ───────────────────────────────────────────────────
                // Only include billing fields that have real values — PayGlocal rejects dummy/NA values (GL-400-002)
                var billingData = new Dictionary<string, object?>
                {
                    { "firstName",    request.FirstName ?? "Customer" },
                    { "lastName",     request.LastName  ?? "User"     },
                    { "emailId",      request.Email     ?? "customer@example.com" },
                    { "addressCountry", "IN" }
                };
                if (!string.IsNullOrWhiteSpace(request.Phone))
                    billingData["phoneNumber"] = request.Phone;
                if (!string.IsNullOrWhiteSpace(request.AddressStreet1))
                    billingData["addressStreet1"] = request.AddressStreet1;
                if (!string.IsNullOrWhiteSpace(request.AddressCity))
                    billingData["addressCity"] = request.AddressCity;
                if (!string.IsNullOrWhiteSpace(request.AddressState))
                    billingData["addressState"] = request.AddressState;
                if (!string.IsNullOrWhiteSpace(request.AddressPostalCode))
                    billingData["addressPostalCode"] = request.AddressPostalCode;

                var payload = new
                {
                    merchantTxnId       = merchantTxnId,
                    paymentData         = new
                    {
                        totalAmount  = request.Amount.ToString("0.00"),
                        txnCurrency  = "INR",
                        billingData  = billingData
                    },
                    merchantCallbackURL = callbackUrl
                };

                var jsonPayload = JsonSerializer.Serialize(payload);
                _logger.LogInformation(
                    "PayGlocal InitiatePayment: MerchantTxnId={TxnId} Amount={Amount} Payload={Payload}",
                    merchantTxnId, request.Amount, jsonPayload);

                // ── Step 1: JWE — encrypt JSON using PayGlocal public key ─────────────
                // SDK: alg=RSA_OAEP_256, enc=A128CBC_HS256
                // JWE extra headers: kid, iat, exp, issued-by, is-digested
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long expMs = 300000; // 5 minutes in ms (per SDK)

                using var encRsa = RSA.Create();
                encRsa.ImportFromPem(pgPublicKeyPem);

                var jweExtraHeaders = new Dictionary<string, object>
                {
                    { "kid",         publicKeyId      },
                    { "iat",         nowMs.ToString() },
                    { "exp",         expMs            },
                    { "issued-by",   merchantId       },
                    { "is-digested", "true"           }
                };

                var jweToken = JWT.Encode(
                    jsonPayload,
                    encRsa,
                    JweAlgorithm.RSA_OAEP_256,
                    JweEncryption.A128CBC_HS256,
                    null,
                    jweExtraHeaders);

                _logger.LogInformation("PayGlocal JWE created OK");

                // ── Step 2: JWS — sign SHA-256 digest of JWE using merchant private key
                // SDK: alg=RS256
                // JWS claimset: { digest, digestAlgorithm, iat, exp }
                // JWS headers:  { kid, x-gl-merchantId, x-gl-enc, issued-by, is-digested }
                var digestBytes = SHA256.HashData(Encoding.UTF8.GetBytes(jweToken));
                var digestB64   = Convert.ToBase64String(digestBytes);

                var jwsClaimset = new Dictionary<string, object>
                {
                    { "digest",          digestB64        },
                    { "digestAlgorithm", "SHA-256"        },
                    { "iat",             nowMs.ToString() },
                    { "exp",             expMs            }
                };
                var jwsClaimsetJson = JsonSerializer.Serialize(jwsClaimset);

                using var signRsa = RSA.Create();
                signRsa.ImportFromPem(privateKeyPem);

                var jwsProtectedHeaders = new Dictionary<string, object>
                {
                    { "kid",             privateKeyId },
                    { "x-gl-merchantId", merchantId   },
                    { "x-gl-enc",        "true"       },
                    { "issued-by",       merchantId   },
                    { "is-digested",     "true"       }
                };

                var jwsToken = JWT.Encode(
                    jwsClaimsetJson,
                    signRsa,
                    JwsAlgorithm.RS256,
                    jwsProtectedHeaders);

                _logger.LogInformation("PayGlocal JWS created OK");

                // ── Step 3: POST — body=JWE (text/plain), header x-gl-token-external=JWS
                var httpReq = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{baseUrl}/gl/v1/payments/initiate/paycollect");

                httpReq.Headers.Add("x-gl-token-external", jwsToken);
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
                    return (false, "Payment initiation failed. Please try again.", null);
                }

                // ── Step 4: Parse response ────────────────────────────────────────────
                // PayGlocal response structure:
                // { "gid": "...", "status": "...", "data": { "redirectUrl": "...", "statusUrl": "..." } }
                var result = JsonSerializer.Deserialize<JsonElement>(responseBody);

                string? gid    = result.TryGetProperty("gid",    out var gEl) ? gEl.GetString() : null;
                string? status = result.TryGetProperty("status", out var sEl) ? sEl.GetString() : null;

                // redirectUrl is nested inside "data" object
                string? redUrl = null;
                if (result.TryGetProperty("data", out var dataEl))
                {
                    redUrl = dataEl.TryGetProperty("redirectUrl", out var rEl) ? rEl.GetString() : null;
                }

                _logger.LogInformation("PayGlocal gid={Gid} status={Status} redirectUrl={Url}", gid, status, redUrl);

                return (true, "Payment initiated successfully", new
                {
                    Gid           = gid,
                    RedirectUrl   = redUrl,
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
