namespace DataAPI.Models
{
    /// <summary>
    /// Сущность со строковым первичным ключом. Используется в общих операциях
    /// (импорт, загрузка по идентификатору).
    /// </summary>
    public interface IEntity
    {
        string Id { get; set; }
    }
}
