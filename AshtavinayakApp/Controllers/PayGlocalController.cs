using AshtavinayakAPP.Models;
using AshtavinayakAPP.Services.PayGlocal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AshtavinayakAPP.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class PayGlocalController : ControllerBase
    {
        private readonly IPayGlocalService _payGlocalService;
        private readonly ILogger<PayGlocalController> _logger;

        public PayGlocalController(IPayGlocalService payGlocalService,
            ILogger<PayGlocalController> logger)
        {
            _payGlocalService = payGlocalService;
            _logger           = logger;
        }

        /// <summary>
        /// Frontend calls this before showing payment.
        /// Returns { Gid, RedirectUrl, MerchantTxnId } — frontend saves Gid then redirects user to RedirectUrl.
        /// After payment, frontend posts Gid as transactionReference to BookCar/CreateBooking.
        /// </summary>
        [Authorize]
        [HttpPost("InitiatePayment")]
        public async Task<IActionResult> InitiatePayment([FromBody] PayGlocalRequestModel model)
        {
            if (model.Amount <= 0)
                return BadRequest(new { Message = "Amount must be greater than 0." });

            var (success, message, data) = await _payGlocalService.InitiatePaymentAsync(model);

            return success
                ? Ok(new { Message = message, Data = data })
                : BadRequest(new { Message = message });
        }

        /// <summary>
        /// PayGlocal calls this after payment completes (success or failure).
        /// No [Authorize] — this endpoint is called by PayGlocal's servers, not the user's app.
        /// Must return 200 immediately so PayGlocal doesn't retry.
        /// Body is a JWE-encrypted payment result — we decrypt and store it in DB.
        /// </summary>
        [AllowAnonymous]
        [HttpPost("Callback")]
        public async Task<IActionResult> Callback()
        {
            // PayGlocal posts callback as form-urlencoded: x-gl-token=<JWS>
            // The JWS is signed by PayGlocal's private key — we verify + decode it
            string rawToken = Request.Form.TryGetValue("x-gl-token", out var tokenVal)
                ? tokenVal.ToString()
                : string.Empty;

            // Fallback: some integrations send raw body instead of form field
            if (string.IsNullOrWhiteSpace(rawToken))
            {
                using var reader = new System.IO.StreamReader(Request.Body);
                rawToken = await reader.ReadToEndAsync();
            }

            _logger.LogInformation("PayGlocal Callback received. TokenLength={Len} Token={Token}",
                rawToken.Length, rawToken.Length > 200 ? rawToken[..200] : rawToken);

            await _payGlocalService.ProcessCallbackAsync(rawToken);

            return Ok();
        }

        /// <summary>
        /// Frontend calls this after user returns from PayGlocal hosted checkout.
        /// Returns payment status so frontend can decide whether to proceed with booking.
        /// </summary>
        [Authorize]
        [HttpGet("VerifyPayment")]
        public async Task<IActionResult> VerifyPayment([FromQuery] string gid)
        {
            if (string.IsNullOrWhiteSpace(gid))
                return BadRequest(new { Message = "gid is required." });

            var txn = await _payGlocalService.GetTransactionAsync(gid);

            if (txn == null)
                return Ok(new
                {
                    Paid    = false,
                    Status  = "PENDING",
                    Message = "Payment result not yet received. Please wait a moment and try again."
                });

            bool paid = txn.Status != null && (
                txn.Status.Equals("SENT_FOR_CAPTURE", StringComparison.OrdinalIgnoreCase) ||
                txn.Status.Equals("AUTHORIZED",       StringComparison.OrdinalIgnoreCase));

            return Ok(new
            {
                Paid          = paid,
                Status        = txn.Status,
                ReasonCode    = txn.ReasonCode,
                PaymentMethod = txn.PaymentMethod,
                Amount        = txn.Amount,
                Message       = paid ? "Payment successful." : (txn.ErrorMessage ?? "Payment was not successful.")
            });
        }
    }
}

