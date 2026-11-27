using System.Diagnostics.CodeAnalysis;

namespace Vesper.Extensions;

internal static class StringExtensions
{
    internal static bool IsBlank([NotNullWhen(false)] this string? value) => string.IsNullOrWhiteSpace(value);

    internal static bool HasValue([NotNullWhen(true)] this string? value) => !string.IsNullOrWhiteSpace(value);

    internal static bool IsEmpty([NotNullWhen(false)] this string? value) => string.IsNullOrEmpty(value);

    internal static bool IsNotEmpty([NotNullWhen(true)] this string? value) => !string.IsNullOrEmpty(value);

    internal static bool EqualsOrdinal(this string? value, string? other) => string.Equals(value, other, StringComparison.Ordinal);

    internal static bool EqualsIgnoreCase(this string? value, string? other) => string.Equals(value, other, StringComparison.OrdinalIgnoreCase);

    internal static bool ContainsIgnoreCase(this string value, string other) => value.Contains(other, StringComparison.OrdinalIgnoreCase);

    internal static bool ContainsIgnoreCase(this ReadOnlySpan<char> value, ReadOnlySpan<char> other) => value.Contains(other, StringComparison.OrdinalIgnoreCase);

    internal static bool StartsWithIgnoreCase(this string value, string other) => value.StartsWith(other, StringComparison.OrdinalIgnoreCase);

    internal static bool StartsWithOrdinal(this string value, string other) => value.StartsWith(other, StringComparison.Ordinal);

    internal static bool EndsWithOrdinal(this string value, string other) => value.EndsWith(other, StringComparison.Ordinal);

    internal static string OrDefault(this string? value, string fallback) => value.IsBlank() ? fallback : value.Trim();
}
