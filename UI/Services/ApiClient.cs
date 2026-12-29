using System.Net.Http.Json;
using UI.Models;

namespace UI.Services;

public class ApiClient
{
    private readonly HttpClient _http;

    public ApiClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<PagedResult<T>> GetPaged<T>(
        string endpoint,
        int page,
        int pageSize,
        string? search = null,
        string? sortBy = null,
        bool sortDescending = false,
        string? branchId = null,
        IReadOnlyDictionary<string, string?>? filters = null)
    {
        var url = $"{endpoint}/paged?page={page}&pageSize={pageSize}";

        if (filters is not null)
        {
            foreach (var (key, value) in filters)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    url += $"&{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(branchId))
        {
            url += $"&branchId={Uri.EscapeDataString(branchId)}";
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            url += $"&search={Uri.EscapeDataString(search)}";
        }

        if (!string.IsNullOrWhiteSpace(sortBy))
        {
            url += $"&sortBy={Uri.EscapeDataString(sortBy)}" +
                   $"&sortDescending={sortDescending.ToString().ToLowerInvariant()}";
        }

        return await _http.GetFromJsonAsync<PagedResult<T>>(url)
            ?? new PagedResult<T>();
    }

    public async Task<List<T>> GetAll<T>(string endpoint)
    {
        return await _http.GetFromJsonAsync<List<T>>($"{endpoint}") ?? [];
    }

    public async Task<T?> GetById<T>(string endpoint, string id)
    {
        return await _http.GetFromJsonAsync<T>($"{endpoint}/{Uri.EscapeDataString(id)}");
    }

    public async Task Create<T>(string endpoint, T item)
    {
        var response = await _http.PostAsJsonAsync(endpoint, item);
        await EnsureSuccessAsync(response);
    }

    public async Task Update<T>(string endpoint, string id, T item)
    {
        var response = await _http.PutAsJsonAsync($"{endpoint}/{Uri.EscapeDataString(id)}", item);
        await EnsureSuccessAsync(response);
    }

    public async Task Delete(string endpoint, string id)
    {
        var response = await _http.DeleteAsync($"{endpoint}/{Uri.EscapeDataString(id)}");
        await EnsureSuccessAsync(response);
    }

    public async Task DeleteMany(string endpoint, IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            await Delete(endpoint, id);
        }
    }

    public async Task<RecommendationAnalysisStatus> GetAnalysisStatusAsync()
    {
        return await _http.GetFromJsonAsync<RecommendationAnalysisStatus>(
            "api/recommendations/analysis/status")
            ?? new RecommendationAnalysisStatus();
    }

    public async Task AnalyzeAsync(RecommendationAnalysisRequest request)
    {
        var response = await _http.PostAsJsonAsync(
            "api/recommendations/analysis",
            request);

        await EnsureSuccessAsync(response);
    }

    public async Task<List<BranchRecommendationSummary>> GetBranchSummaryAsync()
    {
        return await _http.GetFromJsonAsync<List<BranchRecommendationSummary>>(
            "api/recommendations/analysis/branches") ?? [];
    }

    /// <summary>
    /// Пробрасывает текст ошибки API (например, «Филиал используется…»), а не только код.
    /// </summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            throw new HttpRequestException(
                "Недостаточно прав для выполнения операции.", null, response.StatusCode);
        }

        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            throw new HttpRequestException(
                "Сеанс завершён. Войдите снова.", null, response.StatusCode);
        }

        var message = await response.Content.ReadAsStringAsync();

        throw new HttpRequestException(
            string.IsNullOrWhiteSpace(message)
                ? $"Ошибка API: {(int)response.StatusCode} {response.ReasonPhrase}"
                : message.Trim('"'),
            null,
            response.StatusCode);
    }

    public async Task<IntegrationSettings> GetSettingsAsync()
    {
        return await _http.GetFromJsonAsync<IntegrationSettings>("api/settings")
               ?? new IntegrationSettings();
    }

    public async Task SaveSettingsAsync(IntegrationSettings settings)
    {
        var response = await _http.PutAsJsonAsync("api/settings", settings);
        await EnsureSuccessAsync(response);
    }

    /// <summary>Загрузить сейчас из файла или каталога настроек. dryRun — только проверить.</summary>
    public async Task<List<ImportResult>> RunImportAsync(bool dryRun)
    {
        var response = await _http.PostAsync($"api/import/run?dryRun={dryRun.ToString().ToLowerInvariant()}", null);

        // 422 — файлы прочитаны, но загрузка не удалась: в ответе подробный результат.
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            return await response.Content.ReadFromJsonAsync<List<ImportResult>>() ?? [];
        }

        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<List<ImportResult>>() ?? [];
    }

    /// <summary>Загрузить файл, выбранный пользователем (JSON, XML, CSV или ZIP).</summary>
    public async Task<ImportResult> UploadImportAsync(Stream content, string fileName, bool dryRun)
    {
        using var form = new MultipartFormDataContent();
        using var file = new StreamContent(content);
        form.Add(file, "file", fileName);

        var response = await _http.PostAsync($"api/import/upload?dryRun={dryRun.ToString().ToLowerInvariant()}", form);

        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            return await response.Content.ReadFromJsonAsync<ImportResult>() ?? new ImportResult();
        }

        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<ImportResult>() ?? new ImportResult();
    }

    public async Task<List<ImportResult>> GetImportHistoryAsync()
    {
        return await _http.GetFromJsonAsync<List<ImportResult>>("api/import/history") ?? [];
    }

    public async Task<List<ProductGroupNode>> GetProductGroupTreeAsync()
    {
        return await _http.GetFromJsonAsync<List<ProductGroupNode>>("api/productgroups/tree") ?? [];
    }

    /// <summary>Подробный расчёт рекомендации. Null — расчёт не сохранён.</summary>
    public async Task<RecommendationCalculationResponse?> GetCalculationAsync(string recommendationId)
    {
        var response = await _http.GetAsync($"api/recommendations/{Uri.EscapeDataString(recommendationId)}/calculation");

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<RecommendationCalculationResponse>();
    }

    public async Task<AbcXyzReport> GetAbcXyzReportAsync(AbcXyzRequest request)
    {
        var response = await _http.PostAsJsonAsync("api/reports/abc-xyz", request);
        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<AbcXyzReport>() ?? new AbcXyzReport();
    }

    public async Task<SalesAnomalyList> GetAnomaliesAsync(
        DateTime? from,
        DateTime? to,
        string? branchId,
        string? productId,
        string? groupId,
        string? status,
        int page,
        int pageSize)
    {
        var query = new List<string> { $"page={page}", $"pageSize={pageSize}" };

        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                query.Add($"{key}={Uri.EscapeDataString(value)}");
            }
        }

        Add("from", from?.ToString("yyyy-MM-dd"));
        Add("to", to?.ToString("yyyy-MM-dd"));
        Add("branchId", branchId);
        Add("productId", productId);
        Add("groupId", groupId);
        Add("status", status);

        var response = await _http.GetAsync($"api/reports/anomalies?{string.Join('&', query)}");
        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<SalesAnomalyList>() ?? new SalesAnomalyList();
    }

    public async Task<SalesSeries> GetSalesSeriesAsync(string productId, string branchId, DateTime? from, DateTime? to)
    {
        var url = $"api/reports/anomalies/series?productId={Uri.EscapeDataString(productId)}" +
                  $"&branchId={Uri.EscapeDataString(branchId)}";

        if (from is not null)
        {
            url += $"&from={from:yyyy-MM-dd}";
        }

        if (to is not null)
        {
            url += $"&to={to:yyyy-MM-dd}";
        }

        var response = await _http.GetAsync(url);
        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<SalesSeries>() ?? new SalesSeries();
    }

    /// <summary>Решение по дню продаж: Exclude, Keep или null (вернуть автоматическое выявление).</summary>
    public async Task MarkAnomalyAsync(SalesAnomalyMarkRequest request)
    {
        var response = await _http.PutAsJsonAsync("api/reports/anomalies/mark", request);
        await EnsureSuccessAsync(response);
    }

    // ---------- Поставщики ----------

    public async Task<List<SupplierSummary>> GetSupplierSummaryAsync()
    {
        return await _http.GetFromJsonAsync<List<SupplierSummary>>("api/suppliers/summary") ?? [];
    }

    /// <summary>Предложения поставщиков по рекомендации с отметкой текущего выбора.</summary>
    public async Task<SupplierOffersResponse> GetRecommendationOffersAsync(string recommendationId)
    {
        var response = await _http.GetAsync($"api/recommendations/{Uri.EscapeDataString(recommendationId)}/offers");
        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<SupplierOffersResponse>() ?? new SupplierOffersResponse();
    }

    /// <summary>Сравнение предложений по товару для филиала и количества.</summary>
    public async Task<SupplierOffersResponse> GetProductOffersAsync(string productId, string? branchId, int quantity)
    {
        var url = $"api/supplierprices/offers?productId={Uri.EscapeDataString(productId)}&quantity={quantity}";

        if (!string.IsNullOrWhiteSpace(branchId))
        {
            url += $"&branchId={Uri.EscapeDataString(branchId)}";
        }

        var response = await _http.GetAsync(url);
        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<SupplierOffersResponse>() ?? new SupplierOffersResponse();
    }

    public async Task<SupplierAssignResult> AssignSupplierAsync(SupplierAssignRequest request)
    {
        var response = await _http.PutAsJsonAsync("api/recommendations/suppliers", request);
        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<SupplierAssignResult>() ?? new SupplierAssignResult();
    }

    public async Task<SupplierAssignResult> ReselectSuppliersAsync(SupplierReselectRequest request)
    {
        var response = await _http.PostAsJsonAsync("api/recommendations/suppliers/reselect", request);
        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<SupplierAssignResult>() ?? new SupplierAssignResult();
    }

    public async Task<List<ProductSupplier>> GetSupplierPinsAsync(string? productId = null, string? supplierId = null)
    {
        var query = new List<string>();

        if (!string.IsNullOrWhiteSpace(productId))
        {
            query.Add($"productId={Uri.EscapeDataString(productId)}");
        }

        if (!string.IsNullOrWhiteSpace(supplierId))
        {
            query.Add($"supplierId={Uri.EscapeDataString(supplierId)}");
        }

        var url = "api/supplierprices/pins" + (query.Count > 0 ? "?" + string.Join('&', query) : string.Empty);
        return await _http.GetFromJsonAsync<List<ProductSupplier>>(url) ?? [];
    }

    public async Task SetSupplierPinAsync(ProductSupplier pin)
    {
        var response = await _http.PutAsJsonAsync("api/supplierprices/pins", pin);
        await EnsureSuccessAsync(response);
    }

    public async Task DeleteSupplierPinAsync(string id)
    {
        var response = await _http.DeleteAsync($"api/supplierprices/pins/{Uri.EscapeDataString(id)}");
        await EnsureSuccessAsync(response);
    }

    public async Task<PurchaseReport> GetPurchaseReportAsync(PurchaseReportRequest request)
    {
        var response = await _http.PostAsJsonAsync("api/reports/purchases", request);
        await EnsureSuccessAsync(response);

        return await response.Content.ReadFromJsonAsync<PurchaseReport>() ?? new PurchaseReport();
    }

    // ---------- Заказы поставщикам ----------

    public async Task<List<PurchaseOrderStatusSummary>> GetOrderSummaryAsync(string? branchId, string? supplierId)
    {
        var url = "api/purchaseorders/summary?";

        if (!string.IsNullOrWhiteSpace(branchId))
        {
            url += $"branchId={Uri.EscapeDataString(branchId)}&";
        }

        if (!string.IsNullOrWhiteSpace(supplierId))
        {
            url += $"supplierId={Uri.EscapeDataString(supplierId)}";
        }

        return await _http.GetFromJsonAsync<List<PurchaseOrderStatusSummary>>(url) ?? [];
    }

    public async Task<PurchaseOrderDetails?> GetOrderAsync(string id)
    {
        var response = await _http.GetAsync($"api/purchaseorders/{Uri.EscapeDataString(id)}");

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<PurchaseOrderDetails>();
    }

    public Task<PurchaseOrder> CreateOrderAsync(CreatePurchaseOrderRequest request) =>
        PostAsync<PurchaseOrder>("api/purchaseorders", request);

    public Task<CreateOrdersResult> CreateOrdersFromRecommendationsAsync(CreateOrdersFromRecommendationsRequest request) =>
        PostAsync<CreateOrdersResult>("api/purchaseorders/from-recommendations", request);

    public async Task<PurchaseOrder> UpdateOrderAsync(string id, UpdatePurchaseOrderRequest request)
    {
        var response = await _http.PutAsJsonAsync($"api/purchaseorders/{Uri.EscapeDataString(id)}", request);
        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<PurchaseOrder>() ?? new PurchaseOrder();
    }

    public Task<PurchaseOrder> ChangeOrderStatusAsync(string id, ChangeOrderStatusRequest request) =>
        PostAsync<PurchaseOrder>($"api/purchaseorders/{Uri.EscapeDataString(id)}/status", request);

    public Task<PurchaseOrder> ReceiveOrderAsync(string id, ReceiveOrderRequest request) =>
        PostAsync<PurchaseOrder>($"api/purchaseorders/{Uri.EscapeDataString(id)}/receive", request);

    public async Task DeleteOrderAsync(string id)
    {
        var response = await _http.DeleteAsync($"api/purchaseorders/{Uri.EscapeDataString(id)}");
        await EnsureSuccessAsync(response);
    }

    public async Task<OrderEmailDraft> GetOrderEmailDraftAsync(string id) =>
        await _http.GetFromJsonAsync<OrderEmailDraft>($"api/purchaseorders/{Uri.EscapeDataString(id)}/email-draft")
        ?? new OrderEmailDraft();

    public Task<SendOrderResult> SendOrderAsync(string id, SendOrderRequest request) =>
        PostAsync<SendOrderResult>($"api/purchaseorders/{Uri.EscapeDataString(id)}/send", request);

    /// <summary>Файл заказа (pdf, xlsx, xml): имя, тип и содержимое.</summary>
    public async Task<(string FileName, string ContentType, byte[] Content)> GetOrderDocumentAsync(string id, string format)
    {
        var response = await _http.GetAsync($"api/purchaseorders/{Uri.EscapeDataString(id)}/document/{format}");
        await EnsureSuccessAsync(response);

        var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                       ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                       ?? $"order.{format}";

        return (fileName,
            response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
            await response.Content.ReadAsByteArrayAsync());
    }

    public async Task<SeasonalityReport> GetSeasonalityReportAsync(string? groupId, string? search, int? historyYears)
    {
        var url = "api/reports/seasonality?";

        if (!string.IsNullOrWhiteSpace(groupId))
        {
            url += $"groupId={Uri.EscapeDataString(groupId)}&";
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            url += $"search={Uri.EscapeDataString(search)}&";
        }

        if (historyYears.HasValue)
        {
            url += $"historyYears={historyYears.Value}";
        }

        return await _http.GetFromJsonAsync<SeasonalityReport>(url) ?? new SeasonalityReport();
    }

    private async Task<T> PostAsync<T>(string url, object body) where T : new()
    {
        var response = await _http.PostAsJsonAsync(url, body);
        await EnsureSuccessAsync(response);
        return await response.Content.ReadFromJsonAsync<T>() ?? new T();
    }
}
