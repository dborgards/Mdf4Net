using System;
using System.Globalization;

namespace Mdf4Net.Internal;

/// <summary>Parses the supported single-input CC text expressions once per conversion.</summary>
internal sealed class AlgebraicFormula
{
    private readonly string _text;
    private int _position;
    private int _terms;

    private AlgebraicFormula(string text) => _text = text;

    internal static Func<double, double>? Parse(string? text)
    {
        if (text is null || text.Length > 4096)
        {
            return null;
        }

        var parser = new AlgebraicFormula(text);
        Func<double, double>? result = parser.Expression(0);
        return parser.Peek() == '\0' && parser._position == text.Length ? result : null;
    }

    private char Peek()
    {
        while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
        {
            _position++;
        }

        return _position < _text.Length ? _text[_position] : '\0';
    }

    private Func<double, double>? Expression(int depth)
    {
        Func<double, double>? left = Product(depth);
        while (left is not null && Peek() is '+' or '-')
        {
            char op = _text[_position++];
            Func<double, double>? right = Product(depth);
            if (right is null)
            {
                return null;
            }

            var first = left;
            left = op == '+' ? x => first(x) + right(x) : x => first(x) - right(x);
        }

        return left;
    }

    private Func<double, double>? Product(int depth)
    {
        Func<double, double>? left = Operand(depth);
        while (left is not null && Peek() is '*' or '/')
        {
            char op = _text[_position++];
            Func<double, double>? right = Operand(depth);
            if (right is null)
            {
                return null;
            }

            var first = left;
            left = op == '*' ? x => first(x) * right(x) : x => first(x) / right(x);
        }

        return left;
    }

    private Func<double, double>? Operand(int depth)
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
            Func<double, double>? argument = Operand(depth + 1);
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
            return x => x;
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
        Func<double, double>? inner = Expression(depth + 1);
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
            "EXP" => x => Math.Exp(inner(x)),
            _ => null,
        };
    }

    private Func<double, double>? Number()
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
