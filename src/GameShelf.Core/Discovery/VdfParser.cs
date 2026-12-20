using System.Text;

namespace GameShelf.Core.Discovery;

public sealed class VdfNode
{
    private readonly Dictionary<string, VdfNode> _children = new(StringComparer.OrdinalIgnoreCase);

    public string? Value { get; set; }
    public bool IsObject => Value is null;
    public IReadOnlyDictionary<string, VdfNode> Children => _children;

    public VdfNode? this[string key] => _children.TryGetValue(key, out var node) ? node : null;

    public string? GetString(string key) => _children.TryGetValue(key, out var node) ? node.Value : null;

    public void SetChild(string key, VdfNode child)
    {
        _children[key] = child;
    }
}

/// <summary>
/// Lightweight recursive Valve KeyValues (.vdf / .acf) parser supporting nested objects,
/// escaped Windows paths, comments, and case-insensitive lookups.
/// </summary>
public static class VdfParser
{
    public static VdfNode Parse(string content)
    {
        var root = new VdfNode();
        if (string.IsNullOrWhiteSpace(content))
        {
            return root;
        }

        int pos = 0;
        ParseObjectBody(content, ref pos, root, isRoot: true);
        return root;
    }

    public static VdfNode ParseFile(string filePath)
    {
        var content = File.ReadAllText(filePath, Encoding.UTF8);
        return Parse(content);
    }

    private static void ParseObjectBody(string text, ref int pos, VdfNode target, bool isRoot)
    {
        while (pos < text.Length)
        {
            SkipWhitespaceAndComments(text, ref pos);
            if (pos >= text.Length)
            {
                break;
            }

            if (text[pos] == '}')
            {
                pos++;
                if (!isRoot)
                {
                    return;
                }

                continue;
            }

            var key = ReadToken(text, ref pos);
            if (key is null)
            {
                break;
            }

            SkipWhitespaceAndComments(text, ref pos);
            if (pos >= text.Length)
            {
                break;
            }

            if (text[pos] == '{')
            {
                pos++;
                var child = new VdfNode();
                ParseObjectBody(text, ref pos, child, isRoot: false);
                target.SetChild(key, child);
            }
            else if (text[pos] == '}')
            {
                pos++;
                if (!isRoot)
                {
                    return;
                }
            }
            else
            {
                var value = ReadToken(text, ref pos) ?? string.Empty;
                target.SetChild(key, new VdfNode { Value = value });
            }
        }
    }

    private static void SkipWhitespaceAndComments(string text, ref int pos)
    {
        while (pos < text.Length)
        {
            char c = text[pos];
            if (char.IsWhiteSpace(c) || c == '\uFEFF')
            {
                pos++;
                continue;
            }

            if (c == '/' && pos + 1 < text.Length && text[pos + 1] == '/')
            {
                pos += 2;
                while (pos < text.Length && text[pos] != '\n' && text[pos] != '\r')
                {
                    pos++;
                }

                continue;
            }

            break;
        }
    }

    private static string? ReadToken(string text, ref int pos)
    {
        SkipWhitespaceAndComments(text, ref pos);
        if (pos >= text.Length)
        {
            return null;
        }

        if (text[pos] == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < text.Length)
            {
                char c = text[pos++];
                if (c == '"')
                {
                    return sb.ToString();
                }

                if (c == '\\' && pos < text.Length)
                {
                    char next = text[pos++];
                    switch (next)
                    {
                        case '\\': sb.Append('\\'); break;
                        case '"': sb.Append('"'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        default:
                            sb.Append('\\');
                            sb.Append(next);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        var unquoted = new StringBuilder();
        while (pos < text.Length)
        {
            char c = text[pos];
            if (char.IsWhiteSpace(c) || c == '{' || c == '}' || c == '"')
            {
                break;
            }

            unquoted.Append(c);
            pos++;
        }

        return unquoted.Length > 0 ? unquoted.ToString() : null;
    }
}
