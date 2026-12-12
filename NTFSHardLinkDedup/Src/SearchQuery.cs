using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NTFSHardLinkDedup.Src
{
    public enum SearchMode
    {
        CaseSensitive,
        Wildcard,
        Regex
    }

    /// <summary>
    /// 解析后的搜索表达式。
    /// 语法：空格 = AND，| = OR，括号改变优先级；引号内为整体；
    /// 支持 size:、path:、name:、hash:、type:file|dir。
    /// </summary>
    public sealed class SearchQuery
    {
        private readonly Node? _root;
        private readonly bool _matchAll;

        private SearchQuery(Node? root, bool matchAll)
        {
            _root = root;
            _matchAll = matchAll;
        }

        public bool IsMatchAll => _matchAll;

        public static SearchQuery MatchAll { get; } = new(null, true);

        public static SearchQuery NoMatch { get; } = new(null, false);

        public bool Matches(ReadOnlySpan<char> path, ulong size, Hash256 hash)
        {
            if (_matchAll)
                return true;

            return _root is not null && _root.Matches(path, size, hash);
        }

        public static SearchQuery ForHash(ReadOnlySpan<byte> hash)
        {
            return new SearchQuery(new HashNode(new Hash256(hash)), false);
        }

        public static SearchQuery Parse(string? text, SearchMode mode)
        {
            if (string.IsNullOrWhiteSpace(text))
                return NoMatch;

            string trimmed = text.Trim();
            if (trimmed == "*")
                return MatchAll;

            if (trimmed.StartsWith("H|", StringComparison.OrdinalIgnoreCase))
            {
                if (!Util.TryParseSha256(trimmed[2..].Trim(), out byte[] hashBytes))
                    throw new FormatException("H| 后必须是 64 位 SHA-256 十六进制字符串。");

                return ForHash(hashBytes);
            }

            List<Token> tokens = Tokenize(trimmed);
            if (tokens.Count == 0)
                return NoMatch;

            var parser = new Parser(tokens, mode);
            Node root = parser.ParseAnd();
            parser.ExpectEnd();
            return new SearchQuery(root, false);
        }

        private static List<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            int i = 0;

            while (i < text.Length)
            {
                char c = text[i];

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (c == '|')
                {
                    tokens.Add(new Token(TokenKind.Or, string.Empty));
                    i++;
                    continue;
                }

                if (c == '(')
                {
                    tokens.Add(new Token(TokenKind.LeftParen, string.Empty));
                    i++;
                    continue;
                }

                if (c == ')')
                {
                    tokens.Add(new Token(TokenKind.RightParen, string.Empty));
                    i++;
                    continue;
                }

                var builder = new StringBuilder();
                bool hasToken = false;

                while (i < text.Length)
                {
                    c = text[i];

                    if (char.IsWhiteSpace(c) || c == '|' || c == '(' || c == ')')
                        break;

                    if (c == '"')
                    {
                        hasToken = true;
                        i++;

                        while (i < text.Length)
                        {
                            c = text[i];

                            if (c == '"')
                            {
                                i++;
                                break;
                            }

                            builder.Append(c);
                            i++;
                        }

                        continue;
                    }

                    builder.Append(c);
                    i++;
                    hasToken = true;
                }

                if (hasToken)
                    tokens.Add(new Token(TokenKind.Text, builder.ToString()));
            }

            return tokens;
        }

        private enum TokenKind
        {
            Text,
            Or,
            LeftParen,
            RightParen
        }

        private readonly record struct Token(TokenKind Kind, string Text);

        private sealed class Parser(List<Token> tokens, SearchMode mode)
        {
            private readonly List<Token> _tokens = tokens;
            private int _index;

            public Node ParseAnd()
            {
                Node left = ParseOr();

                while (PeekKind() is TokenKind.Text or TokenKind.LeftParen)
                {
                    Node right = ParseOr();
                    left = new AndNode(left, right);
                }

                return left;
            }

            public void ExpectEnd()
            {
                if (_index != _tokens.Count)
                    throw new FormatException("搜索表达式存在多余内容。");
            }

            private Node ParseOr()
            {
                Node left = ParsePrimary();

                while (Match(TokenKind.Or))
                {
                    Node right = ParsePrimary();
                    left = new OrNode(left, right);
                }

                return left;
            }

            private Node ParsePrimary()
            {
                if (Match(TokenKind.LeftParen))
                {
                    Node node = ParseAnd();
                    if (!Match(TokenKind.RightParen))
                        throw new FormatException("搜索表达式缺少右括号。");
                    return node;
                }

                if (PeekKind() != TokenKind.Text)
                    throw new FormatException("搜索表达式缺少搜索项。");

                Token token = _tokens[_index++];
                return ParseTerm(token.Text);
            }

            private Node ParseTerm(string term)
            {
                if (term.StartsWith("size:", StringComparison.OrdinalIgnoreCase))
                    return ParseSize(term[5..]);

                if (term.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
                    return new TextNode(term[5..], mode, matchName: false);

                if (term.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                    return new TextNode(term[5..], mode, matchName: true);

                if (term.StartsWith("hash:", StringComparison.OrdinalIgnoreCase))
                {
                    string value = term[5..].Trim();
                    if (!Util.TryParseSha256(value, out byte[] bytes))
                        throw new FormatException("hash: 后必须是 64 位 SHA-256 十六进制字符串。");

                    return new HashNode(new Hash256(bytes));
                }

                if (term.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
                {
                    string value = term[5..].Trim();
                    if (value.Equals("dir", StringComparison.OrdinalIgnoreCase) ||
                        value.Equals("directory", StringComparison.OrdinalIgnoreCase))
                    {
                        return new TypeNode(true);
                    }

                    if (value.Equals("file", StringComparison.OrdinalIgnoreCase))
                        return new TypeNode(false);

                    throw new FormatException("type: 仅支持 file 或 dir。");
                }

                return new TextNode(term, mode, matchName: false);
            }

            private static Node ParseSize(string value)
            {
                value = value.Trim();
                if (value.Length == 0)
                    throw new FormatException("size: 后缺少比较值。");

                ComparisonOperator op = ComparisonOperator.Equal;
                if (value.StartsWith(">=", StringComparison.Ordinal))
                {
                    op = ComparisonOperator.GreaterOrEqual;
                    value = value[2..];
                }
                else if (value.StartsWith("<=", StringComparison.Ordinal))
                {
                    op = ComparisonOperator.LessOrEqual;
                    value = value[2..];
                }
                else if (value.StartsWith("!=", StringComparison.Ordinal))
                {
                    op = ComparisonOperator.NotEqual;
                    value = value[2..];
                }
                else if (value.StartsWith(">", StringComparison.Ordinal))
                {
                    op = ComparisonOperator.Greater;
                    value = value[1..];
                }
                else if (value.StartsWith("<", StringComparison.Ordinal))
                {
                    op = ComparisonOperator.Less;
                    value = value[1..];
                }
                else if (value.StartsWith("=", StringComparison.Ordinal))
                {
                    op = ComparisonOperator.Equal;
                    value = value[1..];
                }

                ulong bytes = ParseByteSize(value.Trim());
                return new SizeNode(op, bytes);
            }

            private static ulong ParseByteSize(string value)
            {
                string numberPart = value;
                ulong multiplier = 1;

                (string Suffix, ulong Multiplier)[] suffixes =
                [
                    ("KIB", 1024UL),
                    ("MIB", 1024UL * 1024),
                    ("GIB", 1024UL * 1024 * 1024),
                    ("TIB", 1024UL * 1024 * 1024 * 1024),
                    ("PIB", 1024UL * 1024 * 1024 * 1024 * 1024),
                    ("KB", 1024UL),
                    ("MB", 1024UL * 1024),
                    ("GB", 1024UL * 1024 * 1024),
                    ("TB", 1024UL * 1024 * 1024 * 1024),
                    ("PB", 1024UL * 1024 * 1024 * 1024 * 1024),
                    ("B", 1UL)
                ];

                foreach ((string suffix, ulong suffixMultiplier) in suffixes)
                {
                    if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        numberPart = value[..^suffix.Length].Trim();
                        multiplier = suffixMultiplier;
                        break;
                    }
                }

                if (!double.TryParse(numberPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
                    number < 0)
                {
                    throw new FormatException($"无法解析大小值：{value}");
                }

                double result = number * multiplier;
                if (result > ulong.MaxValue)
                    throw new FormatException($"大小值超出范围：{value}");

                return (ulong)result;
            }

            private bool Match(TokenKind kind)
            {
                if (PeekKind() != kind)
                    return false;

                _index++;
                return true;
            }

            private TokenKind PeekKind()
            {
                return _index < _tokens.Count ? _tokens[_index].Kind : (TokenKind)(-1);
            }
        }

        private abstract class Node
        {
            public abstract bool Matches(ReadOnlySpan<char> path, ulong size, Hash256 hash);
        }

        private sealed class AndNode(Node left, Node right) : Node
        {
            private readonly Node _left = left;
            private readonly Node _right = right;

            public override bool Matches(ReadOnlySpan<char> path, ulong size, Hash256 hash)
                => _left.Matches(path, size, hash) && _right.Matches(path, size, hash);
        }

        private sealed class OrNode(Node left, Node right) : Node
        {
            private readonly Node _left = left;
            private readonly Node _right = right;

            public override bool Matches(ReadOnlySpan<char> path, ulong size, Hash256 hash)
                => _left.Matches(path, size, hash) || _right.Matches(path, size, hash);
        }

        private sealed class TextNode : Node
        {
            private readonly string _text;
            private readonly string? _alternateText;
            private readonly bool _matchName;
            private readonly Regex? _regex;
            private readonly Regex? _alternateRegex;

            public TextNode(string text, SearchMode mode, bool matchName)
            {
                _text = text;
                _matchName = matchName;

                if (text.Contains('/'))
                    _alternateText = text.Replace('/', '\\');
                else if (text.Contains('\\'))
                    _alternateText = text.Replace('\\', '/');

                if (mode == SearchMode.Wildcard)
                {
                    _regex = CreateWildcardRegex(text);
                    _alternateRegex = _alternateText is null ? null : CreateWildcardRegex(_alternateText);
                }
                else if (mode == SearchMode.Regex)
                {
                    try
                    {
                        _regex = new Regex(
                            text,
                            RegexOptions.CultureInvariant | RegexOptions.Singleline,
                            TimeSpan.FromSeconds(2));
                    }
                    catch (ArgumentException ex)
                    {
                        throw new FormatException($"无效的正则表达式：{ex.Message}", ex);
                    }
                }
            }

            public override bool Matches(ReadOnlySpan<char> path, ulong size, Hash256 hash)
            {
                ReadOnlySpan<char> target = path;

                if (_matchName)
                {
                    int separator = path.LastIndexOf('\\');
                    if (separator >= 0)
                        target = path[(separator + 1)..];
                }

                if (_regex is not null)
                {
                    try
                    {
                        return _regex.IsMatch(target) ||
                               (_alternateRegex is not null && _alternateRegex.IsMatch(target));
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        return false;
                    }
                }

                if (target.IndexOf(_text.AsSpan(), StringComparison.Ordinal) >= 0)
                    return true;

                return _alternateText is not null &&
                       target.IndexOf(_alternateText.AsSpan(), StringComparison.Ordinal) >= 0;
            }

            private static Regex CreateWildcardRegex(string pattern)
            {
                return new Regex(
                    ".*" + WildcardToRegex(pattern) + ".*",
                    RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking,
                    TimeSpan.FromSeconds(2));
            }

            private static string WildcardToRegex(string pattern)
            {
                var builder = new StringBuilder(pattern.Length + 8);

                foreach (char c in pattern)
                {
                    builder.Append(c switch
                    {
                        '*' => ".*",
                        '?' => ".",
                        _ => Regex.Escape(c.ToString())
                    });
                }

                return builder.ToString();
            }
        }

        private sealed class SizeNode(ComparisonOperator op, ulong value) : Node
        {
            private readonly ComparisonOperator _op = op;
            private readonly ulong _value = value;

            public override bool Matches(ReadOnlySpan<char> path, ulong size, Hash256 hash)
            {
                return _op switch
                {
                    ComparisonOperator.Equal => size == _value,
                    ComparisonOperator.NotEqual => size != _value,
                    ComparisonOperator.Greater => size > _value,
                    ComparisonOperator.GreaterOrEqual => size >= _value,
                    ComparisonOperator.Less => size < _value,
                    ComparisonOperator.LessOrEqual => size <= _value,
                    _ => false
                };
            }
        }

        private sealed class HashNode(Hash256 hash) : Node
        {
            private readonly Hash256 _hash = hash;

            public override bool Matches(ReadOnlySpan<char> path, ulong size, Hash256 entryHash)
                => entryHash == _hash;
        }

        private sealed class TypeNode(bool directory) : Node
        {
            private readonly bool _directory = directory;

            public override bool Matches(ReadOnlySpan<char> path, ulong size, Hash256 hash)
                => (hash == Hash256.DirectoryMarker) == _directory;
        }

        private enum ComparisonOperator
        {
            Equal,
            NotEqual,
            Greater,
            GreaterOrEqual,
            Less,
            LessOrEqual
        }
    }
}
