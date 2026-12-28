namespace DataAPI.Models
{
    public class Product : ITenantEntity
    {
        /// <summary>Организация-владелец. Заполняется сервером, клиенту не передаётся.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int DeliveryDays { get; set; }
        public int StorageLife { get; set; }

        /// <summary>
        /// Базовая единица измерения. В ней хранятся движения, остатки и рекомендации.
        /// </summary>
        public string UnitId { get; set; } = Unit.DefaultId;

        /// <summary>
        /// Единица закупки (например, упаковка). Если не задана — закупка в базовой единице.
        /// </summary>
        public string? PurchaseUnitId { get; set; }

        /// <summary>
        /// Количество базовых единиц в одной единице закупки. Итог рекомендации
        /// округляется вверх до кратного этому значению.
        /// </summary>
        public int PurchaseUnitRatio { get; set; } = 1;

        /// <summary>
        /// Минимальное количество (в базовых единицах), которое закупается безусловно
        /// в каждом филиале — даже при нулевом спросе или достаточном остатке.
        /// </summary>
        public int MinPurchaseQuantity { get; set; }

        /// <summary>Группа товаров (узел иерархии). Null — без группы.</summary>
        public string? GroupId { get; set; }

        /// <summary>Категория товара. Null — без категории.</summary>
        public string? CategoryId { get; set; }

        /// <summary>
        /// Цена за базовую единицу. Используется в ABC-анализе по выручке
        /// (если цена не задана, вклад товара в выручку считается нулевым).
        /// </summary>
        public decimal Price { get; set; }
    }
}
