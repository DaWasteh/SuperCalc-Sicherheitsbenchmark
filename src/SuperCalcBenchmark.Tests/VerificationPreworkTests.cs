using System.Text;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Tests;

internal static partial class TestRunner
{
    private static void OfficialV4ExactLexicographicAssignment()
    {
        // Construct a 4x4 assignment instance where 3 full matches (0.89 each) compete against
        // 4 partial matches (0.74 each). Under official-v3's 10 + 5 + score encoding,
        // 3 * 15.89 = 47.67 > 4 * 10.74 = 42.96, so only 3 vulnerabilities are credited.
        // Under official-v4's exact lexicographic Int128 encoding, 4 credited vulnerabilities win.
        var (wCount, wFull, wScore) = ScoringEngine.ComputeLexicographicScales(4);
        var full89 = wCount + wFull + 8900 * wScore + 9000;
        var partial74 = wCount + 7400 * wScore + 9000;

        var weights = new Int128[4, 4];
        // Rows 0, 1, 2 can take full match on cols 0, 1, 2 OR partial match on cols 1, 2, 3.
        // Row 3 can only take partial match on col 0.
        weights[0, 0] = full89;
        weights[0, 1] = partial74;
        weights[1, 1] = full89;
        weights[1, 2] = partial74;
        weights[2, 2] = full89;
        weights[2, 3] = partial74;
        weights[3, 0] = partial74;

        var solution = ScoringEngine.HungarianMaximizeExact(weights, 4, 4);
        Assert(solution.Assignment[0] == 1 && solution.Assignment[1] == 2 && solution.Assignment[2] == 3 && solution.Assignment[3] == 0,
            $"official-v4 exact Hungarian must choose the 4-match solution over 3 full matches, got [{string.Join(", ", solution.Assignment)}]");

        // Verify the primal-dual optimality certificate: u[i] + v[j] >= w[i, j] everywhere,
        // and equality holds on every matched edge.
        for (var i = 0; i < 4; i++)
        {
            for (var j = 0; j < 4; j++)
            {
                var lhs = solution.RowPotentials[i] + solution.ColumnPotentials[j];
                Assert(lhs >= weights[i, j], $"dual feasibility failed at ({i},{j}): {lhs} < {weights[i, j]}");
            }

            var matchedCol = solution.Assignment[i];
            var matchedLhs = solution.RowPotentials[i] + solution.ColumnPotentials[matchedCol];
            Assert(matchedLhs == weights[i, matchedCol], $"complementary slackness failed at ({i},{matchedCol}): {matchedLhs} != {weights[i, matchedCol]}");
        }
    }

    private static void GroundTruthValidatorRejectsInvalidSeverityAndCwe()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-gt-sev-cwe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRoot);
            var sourcePath = Path.Combine(tempRoot, "mini.cpp");
            File.WriteAllText(sourcePath, "int main(){ return dangerous(user_input); }\n", Encoding.UTF8);
            var hash = GroundTruthStore.ComputeSha256(sourcePath);
            var gtPath = Path.Combine(tempRoot, "ground_truth.json");
            File.WriteAllText(gtPath, $$"""
{
  "benchmark_id": "mini",
  "source_file": "mini.cpp",
  "source_sha256": "{{hash}}",
  "vulnerabilities": [
    {
      "id": "MINI-001",
      "title": "Bad severity and CWE",
      "severity": "Extreme",
      "cwe": ["CWE-abc", ""],
      "strict_scoreable": true,
      "locations": [{ "file": "mini.cpp", "symbol": "main", "line_start": 1, "line_end": 1 }],
      "aliases": ["dangerous"],
      "required_evidence": ["dangerous(user_input)"]
    },
    {
      "id": "MINI-002",
      "title": "Missing CWE",
      "severity": "High",
      "cwe": [],
      "strict_scoreable": true,
      "locations": [{ "file": "mini.cpp", "symbol": "main", "line_start": 1, "line_end": 1 }],
      "aliases": ["dangerous"],
      "required_evidence": ["dangerous(user_input)"]
    }
  ]
}
""", Encoding.UTF8);

            var result = new GroundTruthStore().Validate(gtPath, sourcePath);
            Assert(!result.IsValid, "invalid severity and CWE entries must fail ground-truth validation");
            Assert(result.Issues.Any(i => i.Severity == "Error" && i.Message.Contains("severity", StringComparison.OrdinalIgnoreCase)),
                "expected severity validation error");
            Assert(result.Issues.Any(i => i.Severity == "Error" && i.Message.Contains("invalid CWE", StringComparison.OrdinalIgnoreCase)),
                "expected invalid CWE format error");
            Assert(result.Issues.Any(i => i.Severity == "Error" && i.Message.Contains("missing required CWE", StringComparison.OrdinalIgnoreCase)),
                "expected missing CWE error");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }
}
