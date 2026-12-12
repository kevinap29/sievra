namespace Sievra.UI.Models;

public sealed record SelectOption<TValue>(
    TValue Value,
    string Label,
    string? Subtitle = null,
    string? Icon = null,
    string? DotClass = null,
    string? Badge = null);
