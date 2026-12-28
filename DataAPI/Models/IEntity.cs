namespace DataAPI.Models
{
    /// <summary>
    /// Сущность со строковым идентификатором. Используется в общих операциях
    /// (импорт, загрузка по идентификатору).
    /// </summary>
    public interface IEntity
    {
        string Id { get; set; }
    }

    /// <summary>
    /// Данные, принадлежащие организации. Первичный ключ — (OrganizationId, Id),
    /// поэтому одинаковые коды из файлов импорта разных организаций не конфликтуют.
    /// Чтение фильтруется по текущей организации глобальным фильтром EF Core.
    /// </summary>
    public interface ITenantEntity : IEntity
    {
        Guid OrganizationId { get; set; }
    }
}
