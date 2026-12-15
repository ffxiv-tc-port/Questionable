using System;
using System.Collections.Generic;
using System.Globalization;
namespace Questionable.Windows;

/// <summary>
/// 每幀重畫的文字：同一個鍵回同一個字串，只有第一次（或清空後）才格式化。
/// 契約：<c>format</c> 的結果只能由鍵與目前文化決定，會變的輸入都要放進鍵；換文化時整份清掉。
/// 只在繪製執行緒用（非執行緒安全）；到上限就整份清空重來，不會無上限長大。
/// </summary>
internal sealed class FormattedTextCache<TKey>(Func<TKey, string> format, int maxEntries, IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
{
    private readonly Dictionary<TKey, string> _texts = new(comparer);
    private CultureInfo? _culture;

    public string Get(TKey key)
    {
        CultureInfo culture = CultureInfo.CurrentCulture;
        if (!ReferenceEquals(culture, _culture))
        {
            _texts.Clear();
            _culture = culture;
        }

        if (_texts.TryGetValue(key, out string? text))
        {
            return text;
        }

        if (_texts.Count >= maxEntries)
        {
            _texts.Clear();
        }

        text = format(key);
        _texts[key] = text;
        return text;
    }
}
