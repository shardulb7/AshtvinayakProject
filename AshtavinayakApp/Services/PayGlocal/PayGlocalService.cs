using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AshtavinayakAPP.Models;
using Jose;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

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
        private readonly AshtvinayakTravelContext _context;
        private readonly IMemoryCache _cache;

        public PayGlocalService(HttpClient httpClient, IConfiguration config,
            ILogger<PayGlocalService> logger, AshtvinayakTravelContext context,
            IMemoryCache cache)
        {
            _httpClient = httpClient;
            _config     = config;
            _logger     = logger;
            _context    = context;
            _cache      = cache;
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

                // redirectUrl and statusUrl are nested inside "data" object
                string? redUrl    = null;
                string? statusUrl = null;
                if (result.TryGetProperty("data", out var dataEl))
                {
                    redUrl    = dataEl.TryGetProperty("redirectUrl", out var rEl)  ? rEl.GetString()  : null;
                    statusUrl = dataEl.TryGetProperty("statusUrl",   out var suEl) ? suEl.GetString() : null;
                }

                // Cache statusUrl for 4 minutes (token expires in 5 min) — used by VerifyPayment
                if (!string.IsNullOrWhiteSpace(gid) && !string.IsNullOrWhiteSpace(statusUrl))
                {
                    _cache.Set($"pg_statusurl_{gid}", statusUrl,
                        TimeSpan.FromMinutes(4));
                    _logger.LogInformation("PayGlocal statusUrl cached for gid={Gid}", gid);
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

        // ── Callback: decode JWS x-gl-token from PayGlocal → store result in DB ──
        public async Task ProcessCallbackAsync(string rawToken)
        {
            try
            {
                _logger.LogInformation("ProcessCallback start. TokenLength={Len}", rawToken.Length);

                string decoded;

                // PayGlocal sends callback as JWS signed with their private key.
                // We verify + decode using their public key (payglocal_public.pem).
                // If decoding fails (e.g. plain JSON in test), fall back to raw.
                try
                {
                    var pgPublicPem = await File.ReadAllTextAsync(_config["PayGlocal:PayGlocalPublicKeyPath"]!);
                    using var rsa = RSA.Create();
                    rsa.ImportFromPem(pgPublicPem);
                    decoded = JWT.Decode(rawToken.Trim(), rsa, JwsAlgorithm.RS256);
                    _logger.LogInformation("PayGlocal Callback JWS verified OK");
                }
                catch (Exception jwsEx)
                {
                    // Fallback: treat as plain JSON (manual test / non-JWS callback)
                    _logger.LogWarning(jwsEx,
                        "PayGlocal Callback: JWS decode failed, trying plain JSON. Token={Token}",
                        rawToken.Length > 300 ? rawToken[..300] : rawToken);
                    decoded = rawToken.Trim();
                }

                _logger.LogInformation("PayGlocal Callback decoded payload: {Payload}", decoded);

                var doc  = JsonDocument.Parse(decoded);
                var root = doc.RootElement;

                string? gid           = root.TryGetProperty("gid",           out var gEl)  ? gEl.GetString()  : null;
                string? merchantTxnId = root.TryGetProperty("merchantTxnId", out var mEl)  ? mEl.GetString()  : null;
                string? status        = root.TryGetProperty("status",        out var sEl)  ? sEl.GetString()  : null;
                string? reasonCode    = root.TryGetProperty("reasonCode",    out var rEl)  ? rEl.GetString()  : null;
                string? paymentMethod = root.TryGetProperty("paymentMethod", out var pmEl) ? pmEl.GetString() : null;

                // Amount may be nested under paymentData.totalAmount or top-level
                decimal? amount = null;
                if (root.TryGetProperty("paymentData", out var pdEl) &&
                    pdEl.TryGetProperty("totalAmount",  out var amEl) &&
                    decimal.TryParse(amEl.GetString(), out var parsedAmt))
                    amount = parsedAmt;

                // Error message from errors.displayMessage
                string? errorMsg = null;
                if (root.TryGetProperty("errors", out var errEl) &&
                    errEl.ValueKind == JsonValueKind.Object &&
                    errEl.TryGetProperty("displayMessage", out var dmEl))
                    errorMsg = dmEl.GetString();

                if (string.IsNullOrWhiteSpace(gid))
                {
                    _logger.LogWarning("PayGlocal Callback: gid missing. Payload={Payload}", decoded);
                    return;
                }

                // Upsert — if PayGlocal retries the callback, update instead of duplicate
                var existing = await _context.PayGlocalTransactions
                    .FirstOrDefaultAsync(t => t.Gid == gid);

                if (existing != null)
                {
                    existing.Status        = status        ?? existing.Status;
                    existing.ReasonCode    = reasonCode    ?? existing.ReasonCode;
                    existing.ErrorMessage  = errorMsg      ?? existing.ErrorMessage;
                    existing.Amount        = amount        ?? existing.Amount;
                    existing.PaymentMethod = paymentMethod ?? existing.PaymentMethod;
                    existing.ReceivedAt    = DateTime.UtcNow;
                    existing.RawPayload    = decoded;
                }
                else
                {
                    _context.PayGlocalTransactions.Add(new PayGlocalTransaction
                    {
                        Gid           = gid,
                        MerchantTxnId = merchantTxnId ?? string.Empty,
                        Status        = status        ?? "UNKNOWN",
                        ReasonCode    = reasonCode,
                        ErrorMessage  = errorMsg,
                        Amount        = amount,
                        PaymentMethod = paymentMethod,
                        ReceivedAt    = DateTime.UtcNow,
                        RawPayload    = decoded
                    });
                }

                await _context.SaveChangesAsync();
                _logger.LogInformation(
                    "PayGlocal Callback stored: gid={Gid} status={Status}", gid, status);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PayGlocal ProcessCallbackAsync exception. Body={Body}",
                    rawToken.Length > 200 ? rawToken[..200] : rawToken);
                // Don't rethrow — always return 200 to PayGlocal
            }
        }

        // ── Verify: check DB first, then use cached statusUrl from initiation ────
        public async Task<PayGlocalTransaction?> GetTransactionAsync(string gid)
        {
            // 1. Fast path — callback already stored in DB
            var existing = await _context.PayGlocalTransactions
                .FirstOrDefaultAsync(t => t.Gid == gid);

            if (existing != null)
                return existing;

            // 2. Callback not received — use the statusUrl PayGlocal gave us at initiation.
            //    That URL already contains a valid PayGlocal-signed x-gl-token (valid 5 min).
            //    We cached it for 4 minutes at initiation time.
            try
            {
                _logger.LogInformation(
                    "PayGlocal: Callback not in DB for gid={Gid}, checking statusUrl cache", gid);

                if (!_cache.TryGetValue($"pg_statusurl_{gid}", out string? statusUrl) ||
                    string.IsNullOrWhiteSpace(statusUrl))
                {
                    _logger.LogWarning(
                        "PayGlocal: No cached statusUrl for gid={Gid} (token expired or server restarted).", gid);
                    return null;
                }

                // Plain GET — the token is already in the URL query string
                var response = await _httpClient.GetAsync(statusUrl);
                var body     = await response.Content.ReadAsStringAsync();

                _logger.LogInformation("PayGlocal statusUrl response: {Status} {Body}",
                    (int)response.StatusCode, body);

                if (!response.IsSuccessStatusCode)
                    return null;

                var doc  = JsonDocument.Parse(body);
                var root = doc.RootElement;

                string? status        = root.TryGetProperty("status",        out var sEl)  ? sEl.GetString()  : null;
                string? reasonCode    = root.TryGetProperty("reasonCode",    out var rEl)  ? rEl.GetString()  : null;
                string? merchantTxnId = root.TryGetProperty("merchantTxnId", out var mEl)  ? mEl.GetString()  : null;
                string? paymentMethod = root.TryGetProperty("paymentMethod", out var pmEl) ? pmEl.GetString() : null;

                decimal? amount = null;
                if (root.TryGetProperty("paymentData", out var pdEl) &&
                    pdEl.TryGetProperty("totalAmount",  out var amEl) &&
                    decimal.TryParse(amEl.GetString(), out var parsedAmt))
                    amount = parsedAmt;

                string? errorMsg = null;
                if (root.TryGetProperty("errors", out var errEl) &&
                    errEl.ValueKind == JsonValueKind.Object &&
                    errEl.TryGetProperty("displayMessage", out var dmEl))
                    errorMsg = dmEl.GetString();

                if (string.IsNullOrWhiteSpace(status))
                    return null;

                // Store in DB — next call hits fast path, no more cache needed
                var txn = new PayGlocalTransaction
                {
                    Gid           = gid,
                    MerchantTxnId = merchantTxnId ?? string.Empty,
                    Status        = status,
                    ReasonCode    = reasonCode,
                    ErrorMessage  = errorMsg,
                    Amount        = amount,
                    PaymentMethod = paymentMethod,
                    ReceivedAt    = DateTime.UtcNow,
                    RawPayload    = body
                };
                _context.PayGlocalTransactions.Add(txn);
                await _context.SaveChangesAsync();

                _logger.LogInformation(
                    "PayGlocal statusUrl result stored: gid={Gid} status={Status}", gid, status);
                return txn;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "PayGlocal GetTransactionAsync statusUrl query failed for gid={Gid}", gid);
                return null;
            }
        }
    }
}
