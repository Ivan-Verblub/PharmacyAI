namespace DataAPI.Common
{
    public static class QueryHelpers
    {
        /// <summary>
        /// Шаблон для ILIKE '%текст%' с экранированием спецсимволов LIKE.
        /// </summary>
        public static string ContainsPattern(string value) =>
            "%" + value.Trim()
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_") + "%";

        public static (int Page, int PageSize) NormalizePaging(int page, int pageSize)
        {
            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 20;
            if (pageSize > 200) pageSize = 200;

            return (page, pageSize);
        }
    }
}
