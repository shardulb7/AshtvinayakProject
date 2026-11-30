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

        /// <summary>
        /// Processes the encrypted callback body sent by PayGlocal after payment.
        /// Decrypts JWE, parses the result and stores it in PayGlocalTransactions table.
        /// </summary>
        Task ProcessCallbackAsync(string encryptedBody);

        /// <summary>
        /// Returns the payment result for a given gid from our DB.
        /// Frontend calls this after returning from hosted checkout.
        /// </summary>
        Task<PayGlocalTransaction?> GetTransactionAsync(string gid);
    }
}

