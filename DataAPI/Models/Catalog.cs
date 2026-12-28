namespace DataAPI.Models
{
    /// <summary>
    /// Группа товаров. Группы образуют дерево произвольной глубины
    /// (например, «Лекарственные средства» → «Анальгетики» → «НПВС»).
    /// Товар относится к одной группе; отчёты и анализ по группе включают подгруппы.
    /// </summary>
    public class ProductGroup : ITenantEntity
    {
        /// <summary>Организация-владелец. Заполняется сервером, клиенту не передаётся.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;

        /// <summary>Родительская группа. Null — группа верхнего уровня.</summary>
        public string? ParentId { get; set; }

        /// <summary>Порядок отображения среди групп одного уровня.</summary>
        public int SortOrder { get; set; }
    }

    /// <summary>
    /// Категория товаров — независимый от иерархии групп признак
    /// (например, «Рецептурные», «Сезонные», «Жизненно важные»).
    /// </summary>
    public class ProductCategory : ITenantEntity
    {
        /// <summary>Организация-владелец. Заполняется сервером, клиенту не передаётся.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid OrganizationId { get; set; }

        public string Id { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
    }

    /// <summary>Группа с количеством товаров (для дерева в интерфейсе).</summary>
    public class ProductGroupNode
    {
        public string Id { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? ParentId { get; set; }
        public int SortOrder { get; set; }
        public int Level { get; set; }

        /// <summary>Полный путь: «Лекарственные средства / Анальгетики».</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>Товаров непосредственно в группе.</summary>
        public int ProductCount { get; set; }

        /// <summary>Товаров в группе с учётом подгрупп.</summary>
        public int TotalProductCount { get; set; }
    }

    /// <summary>Операции с деревом групп.</summary>
    public static class ProductGroupTree
    {
        /// <summary>
        /// Идентификаторы группы и всех её потомков.
        /// </summary>
        public static HashSet<string> WithDescendants(IEnumerable<ProductGroup> groups, string groupId)
        {
            var children = groups
                .Where(x => !string.IsNullOrWhiteSpace(x.ParentId))
                .GroupBy(x => x.ParentId!)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

            var result = new HashSet<string> { groupId };
            var queue = new Queue<string>();
            queue.Enqueue(groupId);

            while (queue.Count > 0)
            {
                if (!children.TryGetValue(queue.Dequeue(), out var list))
                {
                    continue;
                }

                foreach (var child in list.Where(result.Add))
                {
                    queue.Enqueue(child);
                }
            }

            return result;
        }

        /// <summary>
        /// Плоский список в порядке обхода дерева (родитель, затем дети) с уровнями и путями.
        /// Группы с несуществующим родителем показываются на верхнем уровне.
        /// </summary>
        public static List<ProductGroupNode> Flatten(
            IReadOnlyCollection<ProductGroup> groups,
            IReadOnlyDictionary<string, int>? productCounts = null)
        {
            var ids = groups.Select(x => x.Id).ToHashSet();

            var byParent = groups
                .GroupBy(x => x.ParentId is not null && ids.Contains(x.ParentId) ? x.ParentId : string.Empty)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderBy(x => x.SortOrder).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList());

            var result = new List<ProductGroupNode>();
            var visited = new HashSet<string>();

            void Visit(string parentKey, int level, string parentPath)
            {
                if (!byParent.TryGetValue(parentKey, out var list))
                {
                    return;
                }

                foreach (var group in list)
                {
                    if (!visited.Add(group.Id))
                    {
                        continue;
                    }

                    var path = string.IsNullOrEmpty(parentPath) ? group.Name : $"{parentPath} / {group.Name}";

                    var node = new ProductGroupNode
                    {
                        Id = group.Id,
                        Code = group.Code,
                        Name = group.Name,
                        ParentId = parentKey.Length == 0 ? null : parentKey,
                        SortOrder = group.SortOrder,
                        Level = level,
                        Path = path,
                        ProductCount = productCounts is not null && productCounts.TryGetValue(group.Id, out var count) ? count : 0
                    };

                    result.Add(node);
                    var start = result.Count;

                    Visit(group.Id, level + 1, path);

                    node.TotalProductCount = node.ProductCount
                        + result.Skip(start).Where(x => x.Level == level + 1).Sum(x => x.TotalProductCount);
                }
            }

            Visit(string.Empty, 0, string.Empty);

            // Циклические ссылки (могли прийти из файла импорта) — выводим отдельно на верхнем уровне.
            foreach (var group in groups.Where(x => !visited.Contains(x.Id)))
            {
                visited.Add(group.Id);
                result.Add(new ProductGroupNode
                {
                    Id = group.Id,
                    Code = group.Code,
                    Name = group.Name,
                    ParentId = group.ParentId,
                    Path = group.Name,
                    ProductCount = productCounts is not null && productCounts.TryGetValue(group.Id, out var count) ? count : 0
                });
            }

            return result;
        }
    }
}
