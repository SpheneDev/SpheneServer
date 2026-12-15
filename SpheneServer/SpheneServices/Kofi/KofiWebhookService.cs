using System.Text.Json;
using System.Text.Json.Serialization;
using SpheneShared.Services;
using SpheneShared.Utils.Configuration;
using SpheneServices.Discord;

namespace SpheneServices.Kofi;

public sealed class KofiWebhookService
{
    private readonly ILogger<KofiWebhookService> _logger;
    private readonly IConfigurationService<ServicesConfiguration> _configuration;
    private readonly DiscordBotServices _botServices;

    public KofiWebhookService(
        ILogger<KofiWebhookService> logger,
        IConfigurationService<ServicesConfiguration> configuration,
        DiscordBotServices botServices)
    {
        _logger = logger;
        _configuration = configuration;
        _botServices = botServices;
    }

    /// <summary>
    /// Processes a Ko-fi webhook payload. Ko-fi is used for plain donations only -
    /// supporter perks are granted exclusively through Patreon's Discord integration,
    /// so this service just logs the incoming payment to the admin channel.
    /// </summary>
    /// <param name="rawData">The raw JSON string from the Ko-fi webhook "data" field.</param>
    /// <returns>True if the webhook was processed successfully, false otherwise.</returns>
    public async Task<bool> ProcessWebhookAsync(string rawData)
    {
        if (string.IsNullOrWhiteSpace(rawData))
        {
            _logger.LogWarning("Ko-fi webhook received with empty data");
            return false;
        }

        KofiWebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<KofiWebhookPayload>(rawData);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deserialize Ko-fi webhook payload");
            return false;
        }

        if (payload == null)
        {
            _logger.LogWarning("Ko-fi webhook payload was null after deserialization");
            return false;
        }

        var expectedToken = _configuration.GetValueOrDefault(nameof(ServicesConfiguration.KofiWebhookToken), string.Empty);
        if (string.IsNullOrEmpty(expectedToken))
        {
            _logger.LogWarning("KofiWebhookToken not configured, ignoring webhook");
            return false;
        }

        if (!string.Equals(payload.VerificationToken, expectedToken, StringComparison.Ordinal))
        {
            _logger.LogWarning("Ko-fi webhook verification token mismatch");
            return false;
        }

        _logger.LogInformation("Ko-fi {type} received: FromName={fromName}, Amount={amount} {currency}, TxId={txId}",
            payload.Type, payload.FromName, payload.Amount, payload.Currency, payload.KofiTransactionId);

        await _botServices.LogToChannel(
            $"Ko-fi {DescribeType(payload)} from '{payload.FromName}' ({payload.Amount} {payload.Currency})" +
            (string.IsNullOrWhiteSpace(payload.Message) ? "." : $" - message: '{payload.Message}'")).ConfigureAwait(false);

        return true;
    }

    private static string DescribeType(KofiWebhookPayload payload)
    {
        return payload.Type switch
        {
            "Donation" => "donation",
            "Subscription" => payload.IsFirstSubscriptionPayment ? "subscription (first payment)" : "subscription payment",
            "Shop Order" => "shop order",
            "Commission" => "commission",
            _ => $"payment ({payload.Type ?? "unknown"})",
        };
    }
}

public sealed class KofiWebhookPayload
{
    [JsonPropertyName("verification_token")]
    public string? VerificationToken { get; set; }

    [JsonPropertyName("message_id")]
    public string? MessageId { get; set; }

    [JsonPropertyName("timestamp")]
    public string? Timestamp { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("is_public")]
    public bool IsPublic { get; set; }

    [JsonPropertyName("from_name")]
    public string? FromName { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("amount")]
    public string? Amount { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("is_subscription_payment")]
    public bool IsSubscriptionPayment { get; set; }

    [JsonPropertyName("is_first_subscription_payment")]
    public bool IsFirstSubscriptionPayment { get; set; }

    [JsonPropertyName("kofi_transaction_id")]
    public string? KofiTransactionId { get; set; }

    [JsonPropertyName("tier_name")]
    public string? TierName { get; set; }

    [JsonPropertyName("shop_items")]
    public object? ShopItems { get; set; }

    [JsonPropertyName("shipping")]
    public object? Shipping { get; set; }
}
