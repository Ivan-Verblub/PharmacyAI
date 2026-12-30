namespace DataAPI.Models
{
    /// <summary>
    /// Филиал (аптека, склад). Движения, остатки и рекомендации привязываются к филиалу.
    /// </summary>
    public class Branch : ITenantEntity
    {
        /// <summary>Организация-владелец. Заполняется сервером, клиенту не передаётся.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public const string DefaultId = "branch-main";

        public string Id { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Address { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;

        /// <summary>GLN точки доставки (для заказов через ЭДО).</summary>
        public string Gln { get; set; } = string.Empty;
    }
}
