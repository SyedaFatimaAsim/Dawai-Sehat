using DawaiSehat.Prescription.Domain;
using FluentAssertions;

namespace DawaiSehat.Prescription.Tests.Catalog;

public class CatalogCsvEdgeCaseTests
{
    private const string Header = "brand_name,generic_name,strength,form";

    [Fact] // PX-74
    public void Parse_UnclosedQuote_ErrorNamesTheLine()
    {
        var act = () => CatalogCsv.Parse($"{Header}\nPanadol,\"Paracetamol,500 mg,Tablet\n");

        act.Should().Throw<CatalogCsvException>().WithMessage("Line 2: a quote is never closed.");
    }

    [Fact] // PX-75
    public void Parse_BlankLines_AreSkippedAndLineNumbersStayRight()
    {
        var act = () => CatalogCsv.Parse($"{Header}\n\nPanadol,Paracetamol,500 mg,Tablet\n   \n\nBrufen,Ibuprofen\n");

        CatalogCsv.Parse($"{Header}\n\nPanadol,Paracetamol,500 mg,Tablet\n   \n").Should().HaveCount(1);
        act.Should().Throw<CatalogCsvException>().WithMessage("Line 6:*"); // the bad row is on line 6 of the file
    }

    [Fact] // PX-76
    public void Parse_NoLineBreakAtTheEnd_ReadsTheLastRow()
    {
        CatalogCsv.Parse($"{Header}\nPanadol,Paracetamol,500 mg,Tablet").Should().ContainSingle();
    }

    [Fact] // PX-77
    public void Parse_MixedLfAndCrlf_ReadsAllRows()
    {
        var rows = CatalogCsv.Parse($"{Header}\r\nA,B,1 mg,Tablet\nC,D,2 mg,Tablet\r\nE,F,3 mg,Tablet");

        rows.Should().HaveCount(3);
    }

    [Theory] // PX-78
    [InlineData("\"abc\"def,Paracetamol,5 mg,Tablet")]
    [InlineData("Panadol,\"Para\" x,5 mg,Tablet")]
    public void Parse_TextAfterAClosingQuote_IsRefusedWithTheLine(string line)
    {
        var act = () => CatalogCsv.Parse($"{Header}\n{line}\n");

        act.Should().Throw<CatalogCsvException>().WithMessage("Line 2: unexpected text after a closing quote.");
    }

    [Fact] // PX-79
    public void Parse_QuoteInsideAnUnquotedField_IsRefused()
    {
        var act = () => CatalogCsv.Parse($"{Header}\nPan\"adol,Paracetamol,5 mg,Tablet\n");

        act.Should().Throw<CatalogCsvException>().WithMessage("Line 2:*quote*");
    }

    [Fact] // PX-80
    public void Parse_SearchTextLongerThanTheColumn_IsRefusedWithTheLine()
    {
        // Every part is within its own limit, but together (503 characters) they do not fit in search_text (500).
        var line = $"{new string('a', 200)},{new string('b', 200)},{new string('c', 50)},{new string('d', 50)}";

        var act = () => CatalogCsv.Parse($"{Header}\n{line}\n");

        act.Should().Throw<CatalogCsvException>().WithMessage("Line 2: the search text is 503 characters, the limit is 500.");
    }
}
