using AshtavinayakAPP.Models;

namespace AshtavinayakAPP.Services.PayGlocal
{
    public interface IPayGlocalService
    {
        /// <summary>
        /// Initiates a PayGlocal PayCollect (hosted checkout) payment.
        /// Returns gid (PayGlocal transaction ID) and redirectUrl for the frontend to redirect the user.
        /// </summary>
        Task<(bool Success, string Message, object Data)> InitiatePaymentAsync(PayGlocalRequestModel request);
    }
}

