using System.Text;
using System.Text.Json;

namespace ChatApp;

internal static class ChatFrame
{
    internal static byte[]? Encode(string? message)
    {
        const int limit = 32 * 1024;
        if (string.IsNullOrWhiteSpace(message) || Encoding.UTF8.GetByteCount(message) > limit)
            return null;

        var frame = JsonSerializer.SerializeToUtf8Bytes(new { data = message });
        return frame.Length <= limit ? frame : null;
    }
}
