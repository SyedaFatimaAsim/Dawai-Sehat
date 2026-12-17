using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Catalog;
using FluentAssertions;

namespace DawaiSehat.Prescription.Tests.Catalog;

public class CatalogCsvTests
{
    private const string Header = "brand_name,generic_name,strength,form\r\n";

    [Fact] // PX-50
    public void Parse_ValidCsv_ReturnsRows()
    {
        var rows = CatalogCsv.Parse(Header + "Panadol,Paracetamol,500 mg,Tablet\r\nBrufen,Ibuprofen,400 mg,Tablet\r\n");

        rows.Should().HaveCount(2);
        rows[0].Should().Be(new CatalogRow("Panadol", "Paracetamol", "500 mg", "Tablet", "panadol paracetamol 500 mg tablet"));
    }

    [Fact] // PX-51
    public void Parse_QuotedFieldWithCommaAndDoubleQuote_IsOneField()
    {
        var rows = CatalogCsv.Parse(Header + "\"Brand, Plus\",\"Gen \"\"X\"\"\",5 mg,Tablet\n");

        rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new { BrandName = "Brand, Plus", GenericName = "Gen \"X\"" });
    }

    [Fact] // PX-52
    public void Parse_RowWithMissingColumn_ErrorNamesTheLine()
    {
        var act = () => CatalogCsv.Parse(Header + "Panadol,Paracetamol,500 mg,Tablet\r\nBrufen,Ibuprofen,400 mg\r\n");

        act.Should().Throw<CatalogCsvException>().WithMessage("Line 3:*4 columns*3.");
    }

    [Fact] // PX-53
    public void Parse_DuplicateKey_ErrorNamesBothLines()
    {
        var act = () => CatalogCsv.Parse(Header + "Panadol,Paracetamol,500 mg,Tablet\r\nPanadol,Paracetamol,500 mg,Tablet\r\n");

        act.Should().Throw<CatalogCsvException>().WithMessage("Line 3: duplicate of line 2*");
    }

    [Theory] // PX-54
    [InlineData(",Paracetamol,500 mg,Tablet", "brand_name")]
    [InlineData("Panadol,  ,500 mg,Tablet", "generic_name")]
    [InlineData("Panadol,Paracetamol,,Tablet", "strength")]
    [InlineData("Panadol,Paracetamol,500 mg,", "form")]
    public void Parse_EmptyField_ErrorNamesLineAndColumn(string line, string column)
    {
        var act = () => CatalogCsv.Parse(Header + line + "\r\n");

        act.Should().Throw<CatalogCsvException>().WithMessage($"Line 2: {column} is empty.");
    }

    [Fact] // PX-55
    public void Parse_TooLongField_IsRefused()
    {
        var act = () => CatalogCsv.Parse(Header + $"Panadol,Paracetamol,{new string('1', 51)},Tablet\r\n");

        act.Should().Throw<CatalogCsvException>().WithMessage("Line 2: strength is longer than 50*");
    }

    [Fact] // PX-56
    public void Parse_WrongHeader_IsRefused()
    {
        var act = () => CatalogCsv.Parse("brand,generic\r\nA,B\r\n");

        act.Should().Throw<CatalogCsvException>().WithMessage("Line 1*");
    }

    [Fact] // PX-57
    public void EmbeddedCatalog_IsValid_HasAtLeast120RowsAndNoDuplicateKeys()
    {
        var rows = CatalogLoader.LoadEmbedded(); // throws with a line number when a row is wrong or duplicated

        rows.Count.Should().BeGreaterThanOrEqualTo(120);
        rows.Select(r => (r.BrandName, r.GenericName, r.Strength, r.Form)).Should().OnlyHaveUniqueItems();
        rows.Should().Contain(r => r.BrandName == "Panadol" && r.GenericName == "Paracetamol");
    }

    [Fact] // PX-58
    public void BuildSearchText_TrimsCollapsesSpacesAndLowercases()
    {
        CatalogCsv.BuildSearchText("  Glucophage ", "METFORMIN", "500   mg", "Tablet").Should().Be("glucophage metformin 500 mg tablet");
    }
}
