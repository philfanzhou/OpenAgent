using System.Globalization;

namespace OpenAgent.Contracts.Configuration;

/// <summary>仅保存租户内的连接引用及允许的输出尺寸。首项为默认尺寸。</summary>
public sealed class ImageModelBinding
{
    public string ProfileId { get; init; } = string.Empty;
    public string[] Sizes { get; init; } = ["1024x1024", "1536x1024", "1024x1536"];

    public static bool AreValid(IReadOnlyList<ImageModelBinding> bindings)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        return bindings.Count <= 16 && bindings.All(binding =>
            binding != null && !string.IsNullOrWhiteSpace(binding.ProfileId) && ids.Add(binding.ProfileId)
            && binding.Sizes is { Length: > 0 and <= 16 }
            && binding.Sizes.All(IsValidSize)
            && binding.Sizes.Distinct(StringComparer.Ordinal).Count() == binding.Sizes.Length);
    }

    private static bool IsValidSize(string? size)
    {
        if (size is not { Length: >= 3 and <= 9 }) return false;
        int split = size.IndexOf('x');
        return split > 0
            && int.TryParse(size.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out int width)
            && int.TryParse(size.AsSpan(split + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int height)
            && width is > 0 and <= 4096 && height is > 0 and <= 4096
            && size == $"{width}x{height}";
    }
}
