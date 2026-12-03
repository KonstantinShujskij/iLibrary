using System.Text;
using Books.Documents.Pdf;
using Xunit;

namespace Books.Tests;

public class PdfMetadataTests
{
    private static byte[] Pdf(string body) => Encoding.UTF8.GetBytes("%PDF-1.4\n" + body + "\n%%EOF\n");

    [Fact]
    public void ReadsInfoDictionaryWithEscapes()
    {
        var info = PdfMetadata.Parse(Pdf("""
            1 0 obj << /Type /Catalog >> endobj
            2 0 obj << /Title (Book \(2nd ed.\) \351t\351) /Author (Jane Doe) >> endobj
            trailer << /Root 1 0 R /Info 2 0 R >>
            """));

        Assert.Equal("Book (2nd ed.) été", info.Title);
        Assert.Equal("Jane Doe", info.Authors);
    }

    [Fact]
    public void DecodesUtf16Strings()
    {
        var info = PdfMetadata.Parse(Pdf("""
            7 0 obj << /Author <FE FF 04 10 04 3d> /Title <FEFF041A043D043804330430> >> endobj
            trailer << /Info 7 0 R >>
            """));

        Assert.Equal("Книга", info.Title);
        Assert.Equal("Ан", info.Authors);
    }

    [Fact]
    public void PrefersXmpMetadata()
    {
        var info = PdfMetadata.Parse(Pdf("""
            3 0 obj << /Type /Metadata /Subtype /XML >> stream
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF><rdf:Description>
              <dc:title><rdf:Alt><rdf:li xml:lang="x-default">Война и мир</rdf:li></rdf:Alt></dc:title>
              <dc:creator><rdf:Seq><rdf:li>Лев Толстой</rdf:li><rdf:li>Соавтор &amp; Ко</rdf:li></rdf:Seq></dc:creator>
            </rdf:Description></rdf:RDF></x:xmpmeta>
            endstream endobj
            2 0 obj << /Title (Other title) /Author (Other author) >> endobj
            trailer << /Info 2 0 R >>
            """));

        Assert.Equal("Война и мир", info.Title);
        Assert.Equal("Лев Толстой, Соавтор & Ко", info.Authors);
    }

    [Fact]
    public void UsesTheLatestIncrementalUpdate()
    {
        var info = PdfMetadata.Parse(Pdf("""
            2 0 obj << /Title (Old) >> endobj
            trailer << /Info 2 0 R >>
            12 0 obj << /Title (New) >> endobj
            trailer << /Info 12 0 R /Prev 100 >>
            """));

        Assert.Equal("New", info.Title);
    }

    [Theory]
    [InlineData("Microsoft Word - report.docx")]
    [InlineData("Untitled")]
    [InlineData("scan_0001.pdf")]
    public void IgnoresJunkTitles(string title)
    {
        var info = PdfMetadata.Parse(Pdf($"""
            2 0 obj << /Title ({title}) /Author (Someone) >> endobj
            trailer << /Info 2 0 R >>
            """));

        Assert.Null(info.Title);
        Assert.Equal("Someone", info.Authors);
    }

    [Fact]
    public void ReturnsNothingWithoutMetadata()
    {
        var info = PdfMetadata.Parse(Pdf("1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>"));

        Assert.Null(info.Title);
        Assert.Null(info.Authors);
    }
}
