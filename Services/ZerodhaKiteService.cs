using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IZerodhaKiteService
{
    ZerodhaStatusResponse GetStatus(string? baseOrigin = null);
    Task<ZerodhaStatusResponse> ExchangeRequestTokenAsync(string requestToken, string? baseOrigin = null, CancellationToken ct = default);
    Task<ZerodhaAccountOverview> GetAccountOverviewAsync(CancellationToken ct = default);
    Task<ZerodhaOrderResult> PlaceOrderAsync(ZerodhaOrderRequest request, CancellationToken ct = default);
    ZerodhaPublisherPayload BuildPublisherPayload(ZerodhaOrderRequest request);
    Task<ZerodhaGttResult> PlaceOcoGttAsync(ZerodhaGttRequest request, CancellationToken ct = default);
    Task<ZerodhaGttResult> ModifyOcoGttAsync(int triggerId, ZerodhaGttRequest request, CancellationToken ct = default);
    Task<bool> DeleteGttAsync(int triggerId, CancellationToken ct = default);
}

/// <summary>
/// Zerodha Kite Connect v3 REST integration designed for the Free Personal Tier:
/// - OAuth daily token exchange (/session/token with SHA-256 checksum)
/// - Order placement (/orders/regular & /orders/amo) with Dry-Run and Max Order Value guardrails
/// - Two-leg OCO GTT placement & ratchet trailing modification (/gtt/triggers)
/// - Equity margins, holdings, order book & active GTT sync
/// Zero paid market-data endpoints are called (quotes/charts stay on Yahoo Finance).
/// </summary>
public sealed class ZerodhaKiteService : IZerodhaKiteService
{
    private const string KiteApiBase = "https://api.kite.trade";
    private const string KiteLoginBase = "https://kite.zerodha.com/connect/login";

    private readonly Func<HttpClient> _httpClientAccessor;
    private readonly IAppSettingsService _appSettings;
    private readonly ILogger<ZerodhaKiteService> _logger;

    public ZerodhaKiteService(
        IHttpClientFactory httpClientFactory,
        IAppSettingsService appSettings,
        ILogger<ZerodhaKiteService> logger)
    {
        _httpClientAccessor = () => httpClientFactory.CreateClient("MarketData");
        _appSettings = appSettings;
        _logger = logger;
    }

    public static ZerodhaKiteService WithHttpClient(
        HttpClient httpClient,
        IAppSettingsService appSettings,
        ILogger<ZerodhaKiteService> logger)
        => new(() => httpClient, appSettings, logger);

    private ZerodhaKiteService(Func<HttpClient> accessor, IAppSettingsService appSettings, ILogger<ZerodhaKiteService> logger)
    {
        _httpClientAccessor = accessor;
        _appSettings = appSettings;
        _logger = logger;
    }

    public static string ComputeSessionChecksum(string apiKey, string requestToken, string apiSecret)
    {
        string raw = $"{apiKey.Trim()}{requestToken.Trim()}{apiSecret.Trim()}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static (string Exchange, string TradingSymbol) ToKiteExchangeAndSymbol(string rawSymbol, string? preferredExchange = null)
    {
        string sym = (rawSymbol ?? string.Empty).Trim().ToUpperInvariant();
        string ex = (preferredExchange ?? string.Empty).Trim().ToUpperInvariant();

        if (sym.EndsWith(".BO", StringComparison.OrdinalIgnoreCase))
        {
            return ("BSE", sym[..^3]);
        }
        if (sym.EndsWith(".NS", StringComparison.OrdinalIgnoreCase))
        {
            return (ex == "BSE" ? "BSE" : "NSE", sym[..^3]);
        }
        return (ex == "BSE" ? "BSE" : "NSE", sym);
    }

    public static decimal RoundToTickSize(decimal price, decimal tick = 0.05m)
    {
        if (price <= 0) return 0m;
        return Math.Round(Math.Round(price / tick, MidpointRounding.AwayFromZero) * tick, 2);
    }

    private static string GetTodayIstKey() => YahooFinanceMarketDataProvider.GetIstNow().ToString("yyyy-MM-dd");

    public ZerodhaStatusResponse GetStatus(string? baseOrigin = null)
    {
        var cfg = _appSettings.GetZerodhaSettings();
        bool configured = !string.IsNullOrWhiteSpace(cfg.ApiKey) && !string.IsNullOrWhiteSpace(cfg.ApiSecret);
        string todayIst = GetTodayIstKey();
        bool hasToken = !string.IsNullOrWhiteSpace(cfg.AccessToken);
        bool connected = configured && hasToken && string.Equals(cfg.SessionDateIst, todayIst, StringComparison.Ordinal);
        bool expired = configured && hasToken && !connected;

        string masked = string.Empty;
        if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
        {
            string k = cfg.ApiKey.Trim();
            masked = k.Length > 6 ? $"{k[..4]}•••{k[^2..]}" : "••••";
        }

        string origin = string.IsNullOrWhiteSpace(baseOrigin) ? "http://localhost:5000" : baseOrigin.TrimEnd('/');
        string redirectUrl = $"{origin}/api/zerodha/callback";
        string loginUrl = !string.IsNullOrWhiteSpace(cfg.ApiKey)
            ? $"{KiteLoginBase}?v=3&api_key={Uri.EscapeDataString(cfg.ApiKey.Trim())}"
            : string.Empty;

        return new ZerodhaStatusResponse
        {
            Configured = configured,
            HasApiKey = !string.IsNullOrWhiteSpace(cfg.ApiKey),
            Connected = connected,
            SessionExpired = expired,
            ApiKeyMasked = masked,
            UserId = cfg.UserId ?? string.Empty,
            UserName = cfg.UserName ?? string.Empty,
            SessionDateIst = cfg.SessionDateIst ?? string.Empty,
            DryRunMode = cfg.DryRunMode,
            MaxOrderValueInr = cfg.MaxOrderValueInr,
            AutoPlaceGttOnBuy = cfg.AutoPlaceGttOnBuy,
            LoginUrl = loginUrl,
            RedirectUrl = redirectUrl
        };
    }

    public async Task<ZerodhaStatusResponse> ExchangeRequestTokenAsync(string requestToken, string? baseOrigin = null, CancellationToken ct = default)
    {
        var cfg = _appSettings.GetZerodhaSettings();
        if (string.IsNullOrWhiteSpace(cfg.ApiKey) || string.IsNullOrWhiteSpace(cfg.ApiSecret))
        {
            throw new InvalidOperationException("Save your Zerodha Kite API Key and API Secret first.");
        }
        if (string.IsNullOrWhiteSpace(requestToken))
        {
            throw new ArgumentException("Missing request_token from Zerodha callback.", nameof(requestToken));
        }

        string checksum = ComputeSessionChecksum(cfg.ApiKey, requestToken, cfg.ApiSecret);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{KiteApiBase}/session/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["api_key"] = cfg.ApiKey.Trim(),
                ["request_token"] = requestToken.Trim(),
                ["checksum"] = checksum
            })
        };
        req.Headers.Add("X-Kite-Version", "3");

        using var resp = await _httpClientAccessor().SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ExtractKiteErrorMessage(body, (int)resp.StatusCode));
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data))
        {
            throw new InvalidOperationException("Unexpected response from Zerodha /session/token.");
        }

        string accessToken = GetJsonStr(data, "access_token");
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException("Zerodha did not return an access_token.");
        }

        string userId = GetJsonStr(data, "user_id");
        string userName = GetJsonStr(data, "user_name");
        string email = GetJsonStr(data, "email");

        await _appSettings.SaveZerodhaSessionAsync(accessToken, GetTodayIstKey(), userId, userName, email, ct);
        return GetStatus(baseOrigin);
    }

    public async Task<ZerodhaAccountOverview> GetAccountOverviewAsync(CancellationToken ct = default)
    {
        var cfg = _appSettings.GetZerodhaSettings();
        var status = GetStatus();
        if (!status.Connected)
        {
            return new ZerodhaAccountOverview
            {
                Connected = false,
                DryRunMode = cfg.DryRunMode,
                UserId = cfg.UserId ?? string.Empty,
                UserName = cfg.UserName ?? string.Empty,
                ErrorMessage = status.SessionExpired
                    ? "Today's Zerodha session expired. Click 'Login with Zerodha Kite' to reconnect."
                    : "Zerodha Kite is not connected yet."
            };
        }

        var overview = new ZerodhaAccountOverview
        {
            Connected = true,
            DryRunMode = cfg.DryRunMode,
            UserId = cfg.UserId ?? string.Empty,
            UserName = cfg.UserName ?? string.Empty
        };

        var errors = new List<string>();
        var marginsTask = FetchMarginsAsync(cfg, ct);
        var holdingsTask = FetchHoldingsAsync(cfg, ct);
        var ordersTask = FetchOrdersAsync(cfg, ct);
        var gttsTask = FetchGttsAsync(cfg, ct);

        try { overview.Margins = await marginsTask; }
        catch (Exception ex) { errors.Add($"Margins: {ex.Message}"); }

        try { overview.Holdings = await holdingsTask; }
        catch (Exception ex) { errors.Add($"Holdings: {ex.Message}"); }

        try { overview.Orders = await ordersTask; }
        catch (Exception ex) { errors.Add($"Orders: {ex.Message}"); }

        try { overview.Gtts = await gttsTask; }
        catch (Exception ex) { errors.Add($"GTTs: {ex.Message}"); }

        if (errors.Count > 0)
        {
            overview.ErrorMessage = string.Join(" | ", errors);
        }

        return overview;
    }

    public async Task<ZerodhaOrderResult> PlaceOrderAsync(ZerodhaOrderRequest request, CancellationToken ct = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        var cfg = _appSettings.GetZerodhaSettings();
        var status = GetStatus();

        if (!cfg.DryRunMode && !status.Connected)
        {
            throw new InvalidOperationException("Connect your Zerodha Kite session for today before placing LIVE orders.");
        }

        var (exchange, tradingSymbol) = ToKiteExchangeAndSymbol(request.Symbol, request.Exchange);
        if (string.IsNullOrWhiteSpace(tradingSymbol))
        {
            throw new ArgumentException("Stock trading symbol is required.", nameof(request));
        }

        string side = string.Equals(request.TransactionType, "SELL", StringComparison.OrdinalIgnoreCase) ? "SELL" : "BUY";
        string orderType = (request.OrderType ?? "LIMIT").Trim().ToUpperInvariant();
        if (orderType is not ("MARKET" or "LIMIT" or "SL" or "SL-M"))
        {
            throw new ArgumentException($"Unsupported order type '{orderType}'.", nameof(request));
        }

        string product = (request.Product ?? "CNC").Trim().ToUpperInvariant();
        if (product is not ("CNC" or "MIS" or "NRML"))
        {
            throw new ArgumentException($"Unsupported product '{product}'.", nameof(request));
        }

        string variety = string.Equals(request.Variety, "amo", StringComparison.OrdinalIgnoreCase) ? "amo" : "regular";
        int qty = request.Quantity;
        if (qty <= 0)
        {
            throw new ArgumentException("Order quantity must be at least 1 share.", nameof(request));
        }

        decimal roundedPrice = orderType is "LIMIT" or "SL" ? RoundToTickSize(request.Price) : 0m;
        decimal roundedTrigger = orderType is "SL" or "SL-M" ? RoundToTickSize(request.TriggerPrice) : 0m;
        if (orderType is "LIMIT" or "SL" && roundedPrice <= 0)
        {
            throw new ArgumentException("Limit price must be greater than zero.", nameof(request));
        }
        if (orderType is "SL" or "SL-M" && roundedTrigger <= 0)
        {
            throw new ArgumentException("Trigger price must be greater than zero for SL/SL-M orders.", nameof(request));
        }

        decimal effectivePrice = roundedPrice > 0 ? roundedPrice : (request.ReferenceLtp > 0 ? request.ReferenceLtp : roundedTrigger);
        decimal estimatedValue = Math.Round(effectivePrice * qty, 2);

        // Hard server-side safety guardrail: block oversized orders exceeding user's configured max cap
        if (estimatedValue > cfg.MaxOrderValueInr)
        {
            throw new InvalidOperationException(
                $"Order value ₹{estimatedValue:N2} exceeds your Zerodha safety cap of ₹{cfg.MaxOrderValueInr:N2}. Reduce quantity or raise the cap in Zerodha Settings.");
        }

        if (cfg.DryRunMode)
        {
            int? dryGttId = null;
            string? dryGttMsg = null;
            if (side == "BUY" && request.AttachOcoGtt && request.StopLossPrice > 0 && request.TargetPrice > 0)
            {
                dryGttId = Random.Shared.Next(700000, 999999);
                dryGttMsg = $"[DRY-RUN] OCO GTT #{dryGttId} simulated: SL ₹{RoundToTickSize(request.StopLossPrice):N2} / Target ₹{RoundToTickSize(request.TargetPrice):N2} ({qty} sh).";
            }

            return new ZerodhaOrderResult
            {
                Success = true,
                IsDryRun = true,
                OrderId = $"DRY-{DateTime.UtcNow:HHmmss}-{Random.Shared.Next(100, 999)}",
                GttTriggerId = dryGttId,
                Exchange = exchange,
                TradingSymbol = tradingSymbol,
                TransactionType = side,
                Quantity = qty,
                EffectivePrice = effectivePrice,
                EstimatedValueInr = estimatedValue,
                Message = $"[DRY-RUN] Simulated {side} {qty} {exchange}:{tradingSymbol} ({product} {orderType}{(roundedPrice > 0 ? $" @ ₹{roundedPrice:N2}" : "")}, {variety.ToUpperInvariant()}). Switch Dry-Run OFF in Zerodha Settings to send real orders.",
                GttMessage = dryGttMsg
            };
        }

        var form = new Dictionary<string, string>
        {
            ["tradingsymbol"] = tradingSymbol,
            ["exchange"] = exchange,
            ["transaction_type"] = side,
            ["order_type"] = orderType,
            ["quantity"] = qty.ToString(CultureInfo.InvariantCulture),
            ["product"] = product,
            ["validity"] = "DAY"
        };
        if (roundedPrice > 0)
        {
            form["price"] = roundedPrice.ToString("0.00", CultureInfo.InvariantCulture);
        }
        if (roundedTrigger > 0)
        {
            form["trigger_price"] = roundedTrigger.ToString("0.00", CultureInfo.InvariantCulture);
        }
        if (!string.IsNullOrWhiteSpace(request.Tag))
        {
            string safeTag = request.Tag.Trim();
            form["tag"] = safeTag.Length > 20 ? safeTag[..20] : safeTag;
        }

        using var httpReq = CreateAuthedRequest(HttpMethod.Post, $"{KiteApiBase}/orders/{variety}", cfg);
        httpReq.Content = new FormUrlEncodedContent(form);

        using var resp = await _httpClientAccessor().SendAsync(httpReq, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            string err = ExtractKiteErrorMessage(body, (int)resp.StatusCode);
            _logger.LogWarning("Zerodha order failed ({Status}): {Error}", (int)resp.StatusCode, err);
            throw new InvalidOperationException(err);
        }

        using var doc = JsonDocument.Parse(body);
        string orderId = doc.RootElement.TryGetProperty("data", out var data)
            ? GetJsonStr(data, "order_id")
            : string.Empty;

        var result = new ZerodhaOrderResult
        {
            Success = true,
            IsDryRun = false,
            OrderId = orderId,
            Exchange = exchange,
            TradingSymbol = tradingSymbol,
            TransactionType = side,
            Quantity = qty,
            EffectivePrice = effectivePrice,
            EstimatedValueInr = estimatedValue,
            Message = $"LIVE Zerodha order placed! Order ID: {orderId} ({side} {qty} {exchange}:{tradingSymbol} · {product} {orderType})."
        };

        // Optionally place 2-leg OCO GTT (Stop-Loss + Target 1) immediately on BUY
        if (side == "BUY" && request.AttachOcoGtt && request.StopLossPrice > 0 && request.TargetPrice > 0)
        {
            try
            {
                var gttRes = await PlaceOcoGttAsync(new ZerodhaGttRequest
                {
                    Symbol = request.Symbol,
                    Exchange = exchange,
                    Quantity = qty,
                    LastPrice = effectivePrice,
                    StopLossPrice = request.StopLossPrice,
                    TargetPrice = request.TargetPrice,
                    Product = product
                }, ct);
                result.GttTriggerId = gttRes.TriggerId;
                result.GttMessage = gttRes.Message;
            }
            catch (Exception gttEx)
            {
                result.GttMessage = $"Order placed (#{orderId}), but OCO GTT could not be created: {gttEx.Message}";
            }
        }

        return result;
    }

    public ZerodhaPublisherPayload BuildPublisherPayload(ZerodhaOrderRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        var cfg = _appSettings.GetZerodhaSettings();
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
        {
            throw new InvalidOperationException("Save your free Zerodha Kite API Key in Zerodha Settings first (no Static IP needed for Kite Publisher).");
        }

        var (exchange, tradingSymbol) = ToKiteExchangeAndSymbol(request.Symbol, request.Exchange);
        if (string.IsNullOrWhiteSpace(tradingSymbol))
        {
            throw new ArgumentException("Stock trading symbol is required.", nameof(request));
        }

        string side = string.Equals(request.TransactionType, "SELL", StringComparison.OrdinalIgnoreCase) ? "SELL" : "BUY";
        string orderType = (request.OrderType ?? "LIMIT").Trim().ToUpperInvariant();
        if (orderType is not ("MARKET" or "LIMIT" or "SL" or "SL-M")) orderType = "LIMIT";

        string product = (request.Product ?? "CNC").Trim().ToUpperInvariant();
        if (product is not ("CNC" or "MIS" or "NRML")) product = "CNC";

        string variety = string.Equals(request.Variety, "amo", StringComparison.OrdinalIgnoreCase) ? "amo" : "regular";
        int qty = request.Quantity;
        if (qty <= 0) throw new ArgumentException("Order quantity must be at least 1 share.", nameof(request));

        decimal roundedPrice = orderType is "LIMIT" or "SL" ? RoundToTickSize(request.Price) : 0m;
        decimal roundedTrigger = orderType is "SL" or "SL-M" ? RoundToTickSize(request.TriggerPrice) : 0m;
        if (orderType is "LIMIT" or "SL" && roundedPrice <= 0)
        {
            throw new ArgumentException("Limit price must be greater than zero.", nameof(request));
        }

        decimal effectivePrice = roundedPrice > 0 ? roundedPrice : (request.ReferenceLtp > 0 ? request.ReferenceLtp : roundedTrigger);
        decimal estimatedValue = Math.Round(effectivePrice * qty, 2);
        if (estimatedValue > cfg.MaxOrderValueInr)
        {
            throw new InvalidOperationException(
                $"Order value ₹{estimatedValue:N2} exceeds your Zerodha safety cap of ₹{cfg.MaxOrderValueInr:N2}. Reduce quantity or raise the cap in Zerodha Settings.");
        }

        var orderObj = new Dictionary<string, object>
        {
            ["variety"] = variety,
            ["exchange"] = exchange,
            ["tradingsymbol"] = tradingSymbol,
            ["transaction_type"] = side,
            ["order_type"] = orderType,
            ["quantity"] = qty,
            ["product"] = product,
            ["readonly"] = false
        };
        if (roundedPrice > 0) orderObj["price"] = roundedPrice;
        if (roundedTrigger > 0) orderObj["trigger_price"] = roundedTrigger;

        return new ZerodhaPublisherPayload
        {
            ActionUrl = "https://kite.zerodha.com/connect/basket",
            ApiKey = cfg.ApiKey.Trim(),
            DataJson = JsonSerializer.Serialize(new[] { orderObj }),
            Exchange = exchange,
            TradingSymbol = tradingSymbol,
            TransactionType = side,
            Quantity = qty,
            EffectivePrice = effectivePrice,
            EstimatedValueInr = estimatedValue
        };
    }

    public Task<ZerodhaGttResult> PlaceOcoGttAsync(ZerodhaGttRequest request, CancellationToken ct = default)
        => UpsertOcoGttAsync(triggerId: null, request, ct);

    public Task<ZerodhaGttResult> ModifyOcoGttAsync(int triggerId, ZerodhaGttRequest request, CancellationToken ct = default)
        => UpsertOcoGttAsync(triggerId, request, ct);

    private async Task<ZerodhaGttResult> UpsertOcoGttAsync(int? triggerId, ZerodhaGttRequest request, CancellationToken ct)
    {
        var cfg = _appSettings.GetZerodhaSettings();
        var status = GetStatus();

        if (!cfg.DryRunMode && !status.Connected)
        {
            throw new InvalidOperationException("Connect your Zerodha Kite session before managing LIVE GTT triggers.");
        }

        var (exchange, tradingSymbol) = ToKiteExchangeAndSymbol(request.Symbol, request.Exchange);
        int qty = request.Quantity;
        decimal sl = RoundToTickSize(request.StopLossPrice);
        decimal target = RoundToTickSize(request.TargetPrice);
        decimal ltp = RoundToTickSize(request.LastPrice);
        string product = string.IsNullOrWhiteSpace(request.Product) ? "CNC" : request.Product.Trim().ToUpperInvariant();

        if (qty <= 0 || sl <= 0 || target <= 0 || ltp <= 0)
        {
            throw new ArgumentException("Valid quantity, last price, stop-loss, and target prices are required for OCO GTT.");
        }
        if (sl >= target)
        {
            throw new ArgumentException("Stop-Loss must be strictly below Target price for an OCO GTT.");
        }
        if (sl >= ltp)
        {
            throw new ArgumentException($"Stop-Loss (₹{sl:N2}) must be below current LTP (₹{ltp:N2}) for Zerodha OCO GTT.");
        }
        if (target <= ltp)
        {
            throw new ArgumentException($"Target (₹{target:N2}) must be above current LTP (₹{ltp:N2}) for Zerodha OCO GTT.");
        }

        if (cfg.DryRunMode)
        {
            int simId = triggerId ?? Random.Shared.Next(700000, 999999);
            return new ZerodhaGttResult
            {
                Success = true,
                IsDryRun = true,
                TriggerId = simId,
                Message = $"[DRY-RUN] OCO GTT #{simId} {(triggerId.HasValue ? "modified" : "placed")} for {exchange}:{tradingSymbol} ({qty} sh · SL ₹{sl:N2} / Target ₹{target:N2})."
            };
        }

        // Exact Kite Connect v3 two-leg OCO GTT format:
        // trigger_values = [Lower_SL_Trigger, Upper_Target_Trigger]
        // orders[0] = SL SELL LIMIT slightly below SL trigger (0.3% buffer for fill reliability), orders[1] = Target SELL LIMIT
        decimal slLimit = RoundToTickSize(sl * 0.997m);
        if (slLimit <= 0) slLimit = sl;

        string conditionJson = JsonSerializer.Serialize(new
        {
            exchange,
            tradingsymbol = tradingSymbol,
            trigger_values = new[] { sl, target },
            last_price = ltp
        });

        string ordersJson = JsonSerializer.Serialize(new object[]
        {
            new
            {
                exchange,
                tradingsymbol = tradingSymbol,
                transaction_type = "SELL",
                quantity = qty,
                order_type = "LIMIT",
                product,
                price = slLimit
            },
            new
            {
                exchange,
                tradingsymbol = tradingSymbol,
                transaction_type = "SELL",
                quantity = qty,
                order_type = "LIMIT",
                product,
                price = target
            }
        });

        string endpoint = triggerId.HasValue
            ? $"{KiteApiBase}/gtt/triggers/{triggerId.Value}"
            : $"{KiteApiBase}/gtt/triggers";
        var method = triggerId.HasValue ? HttpMethod.Put : HttpMethod.Post;

        using var httpReq = CreateAuthedRequest(method, endpoint, cfg);
        httpReq.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["type"] = "two-leg",
            ["condition"] = conditionJson,
            ["orders"] = ordersJson
        });

        using var resp = await _httpClientAccessor().SendAsync(httpReq, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ExtractKiteErrorMessage(body, (int)resp.StatusCode));
        }

        using var doc = JsonDocument.Parse(body);
        int id = triggerId ?? 0;
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("trigger_id", out var tid) &&
            tid.ValueKind == JsonValueKind.Number)
        {
            id = tid.GetInt32();
        }

        return new ZerodhaGttResult
        {
            Success = true,
            IsDryRun = false,
            TriggerId = id,
            Message = $"LIVE Zerodha OCO GTT #{id} {(triggerId.HasValue ? "updated" : "created")}: SL ₹{sl:N2} / Target ₹{target:N2} ({qty} sh)."
        };
    }

    public async Task<bool> DeleteGttAsync(int triggerId, CancellationToken ct = default)
    {
        var cfg = _appSettings.GetZerodhaSettings();
        if (cfg.DryRunMode) return true;
        if (!GetStatus().Connected)
        {
            throw new InvalidOperationException("Connect your Zerodha Kite session first.");
        }

        using var req = CreateAuthedRequest(HttpMethod.Delete, $"{KiteApiBase}/gtt/triggers/{triggerId}", cfg);
        using var resp = await _httpClientAccessor().SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            string body = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException(ExtractKiteErrorMessage(body, (int)resp.StatusCode));
        }
        return true;
    }

    private async Task<ZerodhaMarginsSummary> FetchMarginsAsync(ZerodhaSettingsConfig cfg, CancellationToken ct)
    {
        using var req = CreateAuthedRequest(HttpMethod.Get, $"{KiteApiBase}/user/margins/equity", cfg);
        using var resp = await _httpClientAccessor().SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(ExtractKiteErrorMessage(body, (int)resp.StatusCode));

        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        var summary = new ZerodhaMarginsSummary
        {
            Enabled = data.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True,
            NetAvailableInr = GetJsonDec(data, "net")
        };
        if (data.TryGetProperty("available", out var avail))
        {
            summary.CashAvailableInr = GetJsonDec(avail, "cash");
            if (summary.CashAvailableInr == 0) summary.CashAvailableInr = GetJsonDec(avail, "live_balance");
        }
        if (data.TryGetProperty("utilised", out var used))
        {
            summary.UsedMarginInr = GetJsonDec(used, "debits");
        }
        return summary;
    }

    private async Task<List<ZerodhaHoldingItem>> FetchHoldingsAsync(ZerodhaSettingsConfig cfg, CancellationToken ct)
    {
        using var req = CreateAuthedRequest(HttpMethod.Get, $"{KiteApiBase}/portfolio/holdings", cfg);
        using var resp = await _httpClientAccessor().SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(ExtractKiteErrorMessage(body, (int)resp.StatusCode));

        var list = new List<ZerodhaHoldingItem>();
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in arr.EnumerateArray())
        {
            string tsym = GetJsonStr(el, "tradingsymbol");
            string ex = GetJsonStr(el, "exchange");
            if (string.IsNullOrWhiteSpace(ex)) ex = "NSE";
            int qty = GetJsonInt(el, "quantity");
            int t1Qty = GetJsonInt(el, "t1_quantity");
            if (qty + t1Qty <= 0) continue;

            list.Add(new ZerodhaHoldingItem
            {
                Symbol = ex.Equals("BSE", StringComparison.OrdinalIgnoreCase) ? $"{tsym}.BO" : $"{tsym}.NS",
                TradingSymbol = tsym,
                Exchange = ex,
                Quantity = qty,
                T1Quantity = t1Qty,
                AveragePrice = GetJsonDec(el, "average_price"),
                LastPrice = GetJsonDec(el, "last_price"),
                Pnl = GetJsonDec(el, "pnl"),
                DayChangePercent = GetJsonDec(el, "day_change_percentage")
            });
        }
        return list;
    }

    private async Task<List<ZerodhaOrderBookItem>> FetchOrdersAsync(ZerodhaSettingsConfig cfg, CancellationToken ct)
    {
        using var req = CreateAuthedRequest(HttpMethod.Get, $"{KiteApiBase}/orders", cfg);
        using var resp = await _httpClientAccessor().SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(ExtractKiteErrorMessage(body, (int)resp.StatusCode));

        var list = new List<ZerodhaOrderBookItem>();
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in arr.EnumerateArray())
        {
            list.Add(new ZerodhaOrderBookItem
            {
                OrderId = GetJsonStr(el, "order_id"),
                TradingSymbol = GetJsonStr(el, "tradingsymbol"),
                Exchange = GetJsonStr(el, "exchange"),
                TransactionType = GetJsonStr(el, "transaction_type"),
                OrderType = GetJsonStr(el, "order_type"),
                Product = GetJsonStr(el, "product"),
                Quantity = GetJsonInt(el, "quantity"),
                FilledQuantity = GetJsonInt(el, "filled_quantity"),
                Price = GetJsonDec(el, "price"),
                AveragePrice = GetJsonDec(el, "average_price"),
                Status = GetJsonStr(el, "status"),
                StatusMessage = GetJsonStr(el, "status_message"),
                OrderTimestamp = GetJsonStr(el, "order_timestamp")
            });
        }
        list.Reverse(); // Newest first
        return list;
    }

    private async Task<List<ZerodhaGttSummary>> FetchGttsAsync(ZerodhaSettingsConfig cfg, CancellationToken ct)
    {
        using var req = CreateAuthedRequest(HttpMethod.Get, $"{KiteApiBase}/gtt/triggers", cfg);
        using var resp = await _httpClientAccessor().SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(ExtractKiteErrorMessage(body, (int)resp.StatusCode));

        var list = new List<ZerodhaGttSummary>();
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in arr.EnumerateArray())
        {
            string status = GetJsonStr(el, "status");
            if (!status.Equals("active", StringComparison.OrdinalIgnoreCase)) continue;

            var summary = new ZerodhaGttSummary
            {
                TriggerId = GetJsonInt(el, "id"),
                Type = GetJsonStr(el, "type"),
                Status = status,
                CreatedAt = GetJsonStr(el, "created_at")
            };

            if (el.TryGetProperty("condition", out var cond))
            {
                summary.TradingSymbol = GetJsonStr(cond, "tradingsymbol");
                summary.Exchange = GetJsonStr(cond, "exchange");
                summary.LastPrice = GetJsonDec(cond, "last_price");
                if (cond.TryGetProperty("trigger_values", out var tvs) && tvs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tv in tvs.EnumerateArray())
                    {
                        if (tv.ValueKind == JsonValueKind.Number) summary.TriggerValues.Add(tv.GetDecimal());
                    }
                }
            }
            if (el.TryGetProperty("orders", out var orders) && orders.ValueKind == JsonValueKind.Array && orders.GetArrayLength() > 0)
            {
                summary.Quantity = GetJsonInt(orders[0], "quantity");
            }
            list.Add(summary);
        }
        return list;
    }

    private static HttpRequestMessage CreateAuthedRequest(HttpMethod method, string url, ZerodhaSettingsConfig cfg)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Kite-Version", "3");
        req.Headers.Add("Authorization", $"token {cfg.ApiKey!.Trim()}:{cfg.AccessToken!.Trim()}");
        return req;
    }

    private static string ExtractKiteErrorMessage(string body, int statusCode)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            string msg = GetJsonStr(doc.RootElement, "message");
            string errType = GetJsonStr(doc.RootElement, "error_type");
            if (!string.IsNullOrWhiteSpace(msg))
            {
                return string.IsNullOrWhiteSpace(errType)
                    ? $"Zerodha Kite ({statusCode}): {msg}"
                    : $"Zerodha Kite ({errType}): {msg}";
            }
        }
        catch
        {
            // Fall through to status code message
        }
        return $"Zerodha Kite API returned HTTP {statusCode}.";
    }

    private static string GetJsonStr(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty) : string.Empty;

    private static int GetJsonInt(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;

    private static decimal GetJsonDec(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out decimal d) ? d : 0m;
}
