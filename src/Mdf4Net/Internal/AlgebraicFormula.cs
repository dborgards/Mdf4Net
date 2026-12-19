using System;
using System.Collections.Generic;
using System.Globalization;

namespace Mdf4Net.Internal;

/// <summary>Parses the supported CC text expressions once per conversion.</summary>
internal sealed class AlgebraicFormula
{
    private readonly string _text;
    private int _position;
    private int _terms;

    private AlgebraicFormula(string text) => _text = text;

    internal static AlgebraicFormula? Parse(string text)
    {
        if (text.Length > 4096)
        {
            return null;
        }

        var parser = new AlgebraicFormula(text);
        parser._evaluate = parser.Expression(0);
        return parser.Peek() == '\0' && parser._position == text.Length && parser._evaluate != null ? parser : null;
    }

    private readonly record struct Inputs(double First, IReadOnlyList<double>? All);
    private Func<Inputs, double>? _evaluate;
    internal int InputCount { get; private set; } = 1;

    internal double Evaluate(double first, IReadOnlyList<double>? inputs = null)
    {
        if (InputCount > (inputs?.Count ?? 1))
            throw new NotSupportedException("This conversion requires additional inputs. Use EvaluateFormula.");
        return _evaluate!(new Inputs(first, inputs));
    }

    private char Peek()
    {
        while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
        {
            _position++;
        }

        return _position < _text.Length ? _text[_position] : '\0';
    }

    // Formula comparisons are exact. IEEE equality leaves NaN unordered and
    // treats the two signed zeros as equal. Both operands are evaluated once.
    private static bool Equal(double left, double right) => !double.IsNaN(left) && left.Equals(right);

    private static bool IsTrue(double value) => !value.Equals(0d);

    private static readonly string[] Operators = { "||", "&&", "==", "!=", "<=", ">=", "<", ">", "+", "-", "**", "*", "/", "%", "^" };

    private Func<Inputs, double>? Expression(int depth, int precedence = 0)
    {
        var left = Operand(depth);
        while (left != null)
        {
            _ = Peek();
            string? op = null;
            foreach (string token in Operators)
            {
                if (_position + token.Length <= _text.Length &&
                    string.CompareOrdinal(_text, _position, token, 0, token.Length) == 0)
                {
                    op = token;
                    break;
                }
            }
            if (op == null) break;
            int rank = op switch
            {
                "||" => 1,
                "&&" => 2,
                "==" or "!=" or "<=" or ">=" or "<" or ">" => 3,
                "+" or "-" => 4,
                "*" or "/" or "%" => 5,
                _ => 6,
            };
            if (rank < precedence) break;
            _position += op.Length;
            bool power = rank == 6;
            var right = Expression(depth + (power ? 1 : 0), power ? rank : rank + 1);
            if (right == null) return null;
            var first = left;
            left = op switch
            {
                "+" => x => first(x) + right(x),
                "-" => x => first(x) - right(x),
                "*" => x => first(x) * right(x),
                "/" => x => first(x) / right(x),
                "%" => x => first(x) % right(x),
                "==" => x => Equal(first(x), right(x)) ? 1 : 0,
                "!=" => x => !Equal(first(x), right(x)) ? 1 : 0,
                "<" => x => first(x) < right(x) ? 1 : 0,
                ">" => x => first(x) > right(x) ? 1 : 0,
                "<=" => x => first(x) <= right(x) ? 1 : 0,
                ">=" => x => first(x) >= right(x) ? 1 : 0,
                "&&" => x => IsTrue(first(x)) && IsTrue(right(x)) ? 1 : 0,
                "||" => x => IsTrue(first(x)) || IsTrue(right(x)) ? 1 : 0,
                _ => x => Math.Pow(first(x), right(x)),
            };
        }
        return left;
    }

    private Func<Inputs, double>? Operand(int depth)
    {
        // Bound both parsing recursion and the depth of a long left-associative expression.
        if (depth > 32 || ++_terms > 128)
        {
            return null;
        }

        char next = Peek();
        if (next is '-' or '+')
        {
            _position++;
            Func<Inputs, double>? argument = Operand(depth + 1);
            return next == '-' && argument is not null ? x => -argument(x) : argument;
        }

        if (char.IsDigit(next) || next == '.')
        {
            return Number();
        }

        int start = _position;
        while (_position < _text.Length && char.IsLetterOrDigit(_text[_position]))
        {
            _position++;
        }

        string name = _text.Substring(start, _position - start).ToUpperInvariant();
        if (name is "X" or "X1")
        {
            return x => x.First;
        }

        if (name.Length > 1 && name[0] == 'X' && int.TryParse(name.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index is >= 2 and <= 128)
        {
            InputCount = Math.Max(InputCount, index);
            return x => x.All![index - 1];
        }

        if (name == "PI")
        {
            return _ => Math.PI;
        }

        if (Peek() != '(')
        {
            return null;
        }

        _position++;
        Func<Inputs, double>? inner = Expression(depth + 1);
        if (inner != null && Peek() == ',')
        {
            _position++;
            var other = Expression(depth + 1);
            if (other == null) return null;
            if (name == "IF" && Peek() == ',')
            {
                _position++;
                var fallback = Expression(depth + 1);
                if (fallback == null || Peek() != ')') return null;
                _position++;
                return x => IsTrue(inner(x)) ? other(x) : fallback(x);
            }
            if (Peek() != ')') return null;
            _position++;
            return name switch
            {
                "MIN" => x => Math.Min(inner(x), other(x)),
                "MAX" => x => Math.Max(inner(x), other(x)),
                "POW" => x => Math.Pow(inner(x), other(x)),
                "ATAN2" => x => Math.Atan2(inner(x), other(x)),
                _ => null,
            };
        }
        if (inner is null || Peek() != ')')
        {
            return null;
        }

        _position++;
        return name switch
        {
            "" => inner,
            "SIN" => x => Math.Sin(inner(x)),
            "COS" => x => Math.Cos(inner(x)),
            "TAN" => x => Math.Tan(inner(x)),
            "ABS" => x => Math.Abs(inner(x)),
            "SQRT" => x => Math.Sqrt(inner(x)),
            "ASIN" => x => Math.Asin(inner(x)),
            "ACOS" => x => Math.Acos(inner(x)),
            "ATAN" => x => Math.Atan(inner(x)),
            "SINH" => x => Math.Sinh(inner(x)),
            "COSH" => x => Math.Cosh(inner(x)),
            "TANH" => x => Math.Tanh(inner(x)),
            "LN" => x => Math.Log(inner(x)),
            "LOG10" => x => Math.Log10(inner(x)),
            "FLOOR" => x => Math.Floor(inner(x)),
            "CEIL" => x => Math.Ceiling(inner(x)),
            "ROUND" => x => Math.Round(inner(x)),
            "EXP" => x => Math.Exp(inner(x)),
            _ => null,
        };
    }

    private Func<Inputs, double>? Number()
    {
        int start = _position;
        while (_position < _text.Length && (char.IsDigit(_text[_position]) || _text[_position] == '.'))
        {
            _position++;
        }

        if (_position < _text.Length && _text[_position] is 'e' or 'E')
        {
            _position++;
            if (_position < _text.Length && _text[_position] is '+' or '-')
            {
                _position++;
            }

            while (_position < _text.Length && char.IsDigit(_text[_position]))
            {
                _position++;
            }
        }

        return double.TryParse(_text.Substring(start, _position - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && !double.IsInfinity(value) ? _ => value : null;
    }
}
