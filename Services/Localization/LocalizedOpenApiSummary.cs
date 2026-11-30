namespace OpenStreamMS.Services.Localization;

/// <summary>Translation keys for request-localized OpenAPI operation text.</summary>
internal sealed record LocalizedOpenApiSummary(string SummaryKey, string? DescriptionKey = null);
