// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of the Sarafan application

namespace Sarafan.Core.Services;

internal static class IndividualInn
{
    public static string? NullIfBlank(string? inn) => string.IsNullOrWhiteSpace(inn) ? null : inn;

    public static string? ValidationError(string inn)
    {
        if (inn.Length != 12 || !inn.All(char.IsAsciiDigit))
            return "ИНН физического лица должен содержать 12 цифр.";

        if (inn == "000000000000"
            || inn[10] != CheckDigit(inn, [7, 2, 4, 10, 3, 5, 9, 4, 6, 8])
            || inn[11] != CheckDigit(inn, [3, 7, 2, 4, 10, 3, 5, 9, 4, 6, 8]))
            return "Проверьте ИНН.";

        return null;
    }

    private static char CheckDigit(string inn, ReadOnlySpan<int> weights)
    {
        var sum = 0;
        for (var i = 0; i < weights.Length; i++)
            sum += (inn[i] - '0') * weights[i];
        return (char)('0' + sum % 11 % 10);
    }
}
