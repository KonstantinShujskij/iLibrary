namespace Books.Documents;

/// <summary>A reflowable book (FB2 now, EPUB later) presented as HTML.</summary>
public interface IFlowDocument
{
    /// <summary>BCP 47 language of the text, used for hyphenation.</summary>
    string Language { get; }

    IReadOnlyList<TocEntry> Toc { get; }

    /// <summary>The book's content as HTML to place inside &lt;main&gt;.</summary>
    string BodyHtml { get; }

    /// <summary>Images and other files the HTML refers to by relative path.</summary>
    bool TryGetResource(string path, out string contentType, out byte[] data);
}

/// <summary>A table of contents line; <paramref name="Anchor"/> is an element id in the HTML.</summary>
public sealed record TocEntry(string Title, string Anchor, int Level);

/// <summary>Catalog information read from the book itself.</summary>
public sealed record BookInfo(string? Title, string? Authors, string? Language, byte[]? Cover);
