using LogHarbor.Core.Query;

namespace LogHarbor.Tests.Query;

public sealed class QueryParserTests
{
    [Theory]
    [InlineData("=")]
    [InlineData("<>")]
    [InlineData("<")]
    [InlineData("<=")]
    [InlineData(">")]
    [InlineData(">=")]
    public void Parses_AllComparisonOperators(string op)
    {
        var node = QueryParser.Parse($"Elapsed {op} 500");

        Assert.Equal(new ComparisonNode(new PropertyOperand("Elapsed"), op, new LiteralOperand(500L)), node);
    }

    // regression: the tokenizer had no '-' branch, so every negative value was a parse error —
    // including the exact string the UI emits when you click a negative property value
    [Theory]
    [InlineData("Delta = -42", -42L)]
    [InlineData("Delta = +42", 42L)]
    [InlineData("Delta <> -1", -1L)]
    public void Parses_SignedIntegerLiterals(string filter, long expected)
    {
        var node = (ComparisonNode)QueryParser.Parse(filter);

        Assert.Equal(new LiteralOperand(expected), node.Right);
    }

    [Fact]
    public void Parses_NegativeDecimalLiteral()
    {
        var node = (ComparisonNode)QueryParser.Parse("Offset > -1.5");

        Assert.Equal(new LiteralOperand(-1.5d), node.Right);
    }

    [Fact]
    public void Parses_NegativeLiteral_OnTheLeftAndInsideParens()
    {
        Assert.Equal(new LiteralOperand(-5L), ((ComparisonNode)QueryParser.Parse("-5 = Delta")).Left);
        Assert.Equal(
            new LiteralOperand(-5L),
            ((ComparisonNode)QueryParser.Parse("(Delta = -5)")).Right);
        // after a logical keyword a value is expected too
        var node = (AndNode)QueryParser.Parse("A = 1 and Delta = -5");
        Assert.Equal(new LiteralOperand(-5L), ((ComparisonNode)node.Right).Right);
    }

    [Theory]
    // after an operand a sign would be arithmetic, which the language does not have
    [InlineData("Delta-1 = 2")]
    [InlineData("Delta = 1-2")]
    [InlineData("Delta = -")]
    [InlineData("Delta = - 42")]
    public void Rejects_SignWhereNoValueIsExpected(string filter)
    {
        Assert.Throws<QueryParseException>(() => QueryParser.Parse(filter));
    }

    [Fact]
    public void Parses_BuiltinField_ToColumn()
    {
        var node = QueryParser.Parse("@Level = 'Error'");

        Assert.Equal(new ComparisonNode(new BuiltinOperand("level"), "=", new LiteralOperand("Error")), node);
    }

    [Theory]
    [InlineData("@Message", "message")]
    [InlineData("@Timestamp", "timestamp")]
    [InlineData("@Exception", "exception")]
    [InlineData("@MessageTemplate", "message_template")]
    [InlineData("@level", "level")]
    public void Parses_AllBuiltinFields(string field, string column)
    {
        var node = QueryParser.Parse($"{field} = 'x'");

        Assert.Equal(new BuiltinOperand(column), ((ComparisonNode)node).Left);
    }

    [Theory]
    [InlineData("42", 42L)]
    [InlineData("3.14", 3.14)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("null", null)]
    public void Parses_Literals(string literal, object? expected)
    {
        var node = QueryParser.Parse($"X = {literal}");

        Assert.Equal(new LiteralOperand(expected), ((ComparisonNode)node).Right);
    }

    [Fact]
    public void Parses_EscapedQuoteInString()
    {
        var node = QueryParser.Parse("Name = 'O''Brien'");

        Assert.Equal(new LiteralOperand("O'Brien"), ((ComparisonNode)node).Right);
    }

    [Fact]
    public void Parses_LikeAndContains_CaseInsensitively()
    {
        Assert.Equal(
            new ComparisonNode(new PropertyOperand("RequestPath"), "like", new LiteralOperand("/api/%")),
            QueryParser.Parse("RequestPath LIKE '/api/%'"));
        Assert.Equal(
            new ComparisonNode(new BuiltinOperand("message"), "contains", new LiteralOperand("timeout")),
            QueryParser.Parse("@Message Contains 'timeout'"));
    }

    [Fact]
    public void Parses_FreeText()
    {
        Assert.Equal(new FreeTextNode("connection refused"), QueryParser.Parse("'connection refused'"));
    }

    [Fact]
    public void Parses_StringFollowedByOperator_AsComparisonNotFreeText()
    {
        var node = QueryParser.Parse("'Error' = @Level");

        Assert.Equal(new ComparisonNode(new LiteralOperand("Error"), "=", new BuiltinOperand("level")), node);
    }

    [Fact]
    public void Parses_Has()
    {
        Assert.Equal(new HasNode("OrderId"), QueryParser.Parse("Has(OrderId)"));
    }

    [Fact]
    public void AndBindsTighterThanOr()
    {
        var node = QueryParser.Parse("A = 1 or B = 2 and C = 3");

        var or = Assert.IsType<OrNode>(node);
        Assert.IsType<ComparisonNode>(or.Left);
        Assert.IsType<AndNode>(or.Right);
    }

    [Fact]
    public void ParensOverridePrecedence()
    {
        var node = QueryParser.Parse("(A = 1 or B = 2) and C = 3");

        var and = Assert.IsType<AndNode>(node);
        Assert.IsType<OrNode>(and.Left);
    }

    [Fact]
    public void NotAppliesToPrimary()
    {
        var node = QueryParser.Parse("not RequestPath like '/health%' and A = 1");

        var and = Assert.IsType<AndNode>(node);
        Assert.IsType<NotNode>(and.Left);
    }

    [Theory]
    [InlineData("@Foo = 1", 0, "unknown built-in field '@Foo'")]
    [InlineData("(A = 1", 6, "expected ')'")]
    [InlineData("A ~ 1", 2, "unexpected character '~'")]
    [InlineData("A = 1 B = 2", 6, "unexpected 'B'")]
    [InlineData("'unterminated", 0, "unterminated string")]
    [InlineData("A like 5", 7, "right side of 'like' must be a string")]
    [InlineData("A contains 5", 11, "right side of 'contains' must be a string")]
    [InlineData("A < null", 2, "null only supports = and <>")]
    [InlineData("A = and", 4, "expected a property, field, or value, got 'and'")]
    [InlineData("A =", 3, "expected a property, field, or value")]
    [InlineData("Has(42)", 4, "expected a property name inside Has()")]
    [InlineData("''", 0, "free-text term cannot be empty")]
    [InlineData("A = 1.2.3", 4, "invalid number '1.2.3'")]
    [InlineData("@ = 1", 0, "expected a field name after '@'")]
    public void Rejects_InvalidFilters_WithPosition(string filter, int position, string message)
    {
        var ex = Assert.Throws<QueryParseException>(() => QueryParser.Parse(filter));

        Assert.Equal(message, ex.Message);
        Assert.Equal(position, ex.Position);
    }

    // recursion depth follows the nesting, and a stack overflow cannot be caught: it ends the process
    [Fact]
    public void Rejects_NestingPastTheLimit()
    {
        var ex = Assert.Throws<QueryParseException>(
            () => QueryParser.Parse(new string('(', 33) + "A = 1" + new string(')', 33)));

        Assert.Equal("too many nested parentheses (limit 32)", ex.Message);
        Assert.Equal(32, ex.Position);
    }

    // a flat chain builds a tree as deep as it is long, which the SQL translator then walks
    [Theory]
    [InlineData("and")]
    [InlineData("or")]
    public void Rejects_MoreConditionsThanTheLimit(string keyword)
    {
        var ex = Assert.Throws<QueryParseException>(
            () => QueryParser.Parse(string.Join($" {keyword} ", Enumerable.Repeat("A = 1", 201))));

        Assert.Equal("too many conditions (limit 200)", ex.Message);
    }

    [Fact]
    public void Rejects_FilterLongerThanTheLimit()
    {
        var ex = Assert.Throws<QueryParseException>(
            () => QueryParser.Parse($"'{new string('a', 9_999)}'"));

        Assert.Equal("filter is too long (limit 10000 characters)", ex.Message);
        Assert.Equal(10_000, ex.Position);
    }

    [Theory]
    [InlineData("", " = 1", 0)]
    [InlineData("A = 1 and ", " = 1", 10)]
    [InlineData("Has(", ")", 4)]
    public void Rejects_APropertyNameLongerThanTheLimit(string before, string after, int position)
    {
        QueryParser.Parse(before + new string('a', 200) + after);

        var ex = Assert.Throws<QueryParseException>(
            () => QueryParser.Parse(before + new string('a', 201) + after));

        Assert.Equal("property name is too long (limit 200 characters)", ex.Message);
        Assert.Equal(position, ex.Position);
    }

    // the message quotes the filter and ends up in the server log through the live-tail hub
    [Fact]
    public void ErrorMessage_IsCappedAndOnOneLine()
    {
        var ex = Assert.Throws<QueryParseException>(
            () => QueryParser.Parse($"A 'first\nfail: forged {new string('x', 5_000)}'"));

        Assert.DoesNotContain('\n', ex.Message);
        Assert.True(ex.Message.Length <= 200, $"message was {ex.Message.Length} characters");
        Assert.Equal(2, ex.Position);
    }

    [Fact]
    public void SiblingParentheses_DoNotCountAsNesting()
    {
        var node = QueryParser.Parse(string.Join(" and ", Enumerable.Repeat("(A = 1)", 40)));

        Assert.IsType<AndNode>(node);
    }

    [Fact]
    public void Rejects_LoneProperty()
    {
        var ex = Assert.Throws<QueryParseException>(() => QueryParser.Parse("UserId"));

        Assert.StartsWith("expected a comparison operator", ex.Message);
    }
}
