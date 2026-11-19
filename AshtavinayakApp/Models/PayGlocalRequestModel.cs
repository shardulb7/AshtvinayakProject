namespace AshtavinayakAPP.Models
{
    /// <summary>
    /// Request model for PayGlocal payment initiation.
    /// Frontend sends this to POST /api/PayGlocal/InitiatePayment.
    /// </summary>
    public class PayGlocalRequestModel
    {
        /// <summary>Total payment amount in INR (e.g. 8.40)</summary>
        public decimal Amount    { get; set; }

        /// <summary>Logged-in user's ID (used to build a unique merchantTxnId)</summary>
        public int?    UserId    { get; set; }

        // Optional billing details — shown on PayGlocal hosted page
        public string? FirstName         { get; set; }
        public string? LastName          { get; set; }
        public string? Email             { get; set; }
        public string? Phone             { get; set; }
        public string? AddressStreet1    { get; set; }
        public string? AddressCity       { get; set; }
        public string? AddressState      { get; set; }
        public string? AddressPostalCode { get; set; }
    }
}

