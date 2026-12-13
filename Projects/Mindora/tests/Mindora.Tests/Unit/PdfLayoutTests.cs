using Mindora.Infrastructure.Extraction;

namespace Mindora.Tests.Unit;

/// <summary>PDF line rebuilding keeps table columns apart. Synthetic word boxes (points, PDF coordinates).</summary>
public class PdfLayoutTests
{
    private static (string, double, double, double, double) W(string text, double left, double bottom, double h = 10) =>
        (text, left, left + text.Length * 5, bottom, h);

    [Fact]
    public void A_wide_gap_on_one_line_is_a_column_boundary_and_a_normal_space_is_not()
    {
        var text = PdfExtractor.RebuildLines([
            W("Benefits", 50, 700), W("upon", 93, 700), W("hiring", 116, 700), W("Benefits", 300, 700), W("upon", 343, 700), W("regularization", 366, 700),
            W("Rice", 50, 685), W("subsidy", 75, 685), W("Leave", 300, 685), W("benefits", 330, 685),
            W("Dear", 50, 650), W("Mr.", 75, 650), W("Agustin,", 93, 650)
        ]);
        Assert.Equal("Benefits upon hiring | Benefits upon regularization\nRice subsidy | Leave benefits\nDear Mr. Agustin,", text);
    }

    [Fact]
    public void A_two_column_list_table_with_wrapped_cells_is_read_column_by_column_and_a_superscript_stays_in_its_line()
    {
        var text = PdfExtractor.RebuildLines([
            W("Hiring", 50, 700), W("Regularization", 300, 700),
            W("-", 50, 685), W("Rice", 58, 685), W("subsidy,", 83, 685), W("-", 300, 685), W("Leave", 308, 685),
            W("pro-rated", 58, 670),
            W("-", 50, 655), W("13", 58, 655), W("th", 70, 659, 6), W("month", 82, 655), W("-", 300, 655), W("HMO", 308, 655),
            W("for", 308, 640), W("dependents", 326, 640),
            W("This", 50, 620), W("offer", 75, 620), W("is", 103, 620), W("subject", 116, 620), W("to", 154, 620), W("clearance", 167, 620),
            W("of", 215, 620), W("checks", 228, 620), W("and", 262, 620), W("medical", 283, 620), W("evaluation", 322, 620)
        ]);
        Assert.Equal(string.Join('\n',
            "Hiring", "- Rice subsidy,", "pro-rated", "- 13 th month",
            "Regularization", "- Leave", "- HMO", "for dependents",
            "This offer is subject to clearance of checks and medical evaluation"), text);
    }

    [Fact]
    public void Key_value_rows_stay_rows()
    {
        var text = PdfExtractor.RebuildLines([
            W("Position", 50, 700), W(":", 200, 700), W("Consultant", 230, 700),
            W("Status", 50, 685), W(":", 200, 685), W("Probationary", 230, 685),
            W("Salary", 50, 670), W(":", 200, 670), W("TEST", 230, 670)
        ]);
        Assert.Equal("Position | : Consultant\nStatus | : Probationary\nSalary | : TEST", text);
    }
}
