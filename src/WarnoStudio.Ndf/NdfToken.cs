namespace WarnoStudio.Ndf;

public enum NdfTokenKind
{
    Identifier,
    Number,
    String,
    LParen,
    RParen,
    LBracket,
    RBracket,
    Equals,
    Comma,
    Colon,
    Operator,
    EndOfFile
}

public readonly record struct NdfToken(
    NdfTokenKind Kind,
    string Text,
    int Line,
    int Column);
