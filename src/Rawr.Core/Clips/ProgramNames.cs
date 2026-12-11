namespace Rawr.Core.Clips;

public static class ProgramNames
{
    private static readonly HashSet<string> GenericTails = new(StringComparer.OrdinalIgnoreCase)
    {
        "client", "game client", "game", "player", "application", "app", "executable", "launcher", "game launcher",
    };

    public static string Pick(string? description, string? product, string fileName)
    {
        var desc = description?.Trim() ?? string.Empty;
        var prod = product?.Trim() ?? string.Empty;
        if (desc.Length > 0 && prod.Length > 0 && desc.Length > prod.Length
            && desc.StartsWith(prod + " ", StringComparison.OrdinalIgnoreCase)
            && GenericTails.Contains(desc[(prod.Length + 1)..].Trim()))
        {
            return prod;
        }

        if (desc.Length > 0) return desc;
        return prod.Length > 0 ? prod : fileName;
    }
}
