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
        /// </summary>
        [AllowAnonymous]
        [HttpPost("Callback")]
        public IActionResult Callback()
        {
            _logger.LogInformation(
                "PayGlocal Callback received. Headers={Headers}",
                string.Join("; ", Request.Headers.Select(h => $"{h.Key}={h.Value}")));

            // Respond 200 immediately — PayGlocal retries if it doesn't get a quick 200
            return Ok();
        }
    }
}

