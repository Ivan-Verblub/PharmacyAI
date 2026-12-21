namespace DataAPI.Models
{
    public class Stock : ITenantEntity
    {
        /// <summary>Организация-владелец. Заполняется сервером, клиенту не передаётся.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;
        public string ProductId { get; set; } = string.Empty;
        public string BranchId { get; set; } = Branch.DefaultId;

        public int Quantity { get; set; }
        public int Reserve { get; set; }
        public int Transit { get; set; }
    }
}
