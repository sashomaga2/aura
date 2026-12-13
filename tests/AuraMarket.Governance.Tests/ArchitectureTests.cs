using System.Text.RegularExpressions;
using AuraMarket.Governance.Entities;
using AuraMarket.Retrieval.Models;
using NetArchTest.Rules;

namespace AuraMarket.Governance.Tests;

public sealed partial class ArchitectureTests
{
    [Fact]
    public void Retrieval_MustNotDependOn_Governance()
    {
        var result = Types.InAssembly(typeof(RetrievalMarker).Assembly)
            .ShouldNot()
            .HaveDependencyOn("AuraMarket.Governance")
            .GetResult();

        Assert.True(result.IsSuccessful);
    }

    [Fact]
    public void Retrieval_MustNotDependOn_IngestionInfrastructureOrApi()
    {
        var result = Types.InAssembly(typeof(RetrievalMarker).Assembly)
            .ShouldNot()
            .HaveDependencyOnAny(
                "AuraMarket.Ingestion",
                "AuraMarket.Infrastructure",
                "AuraMarket.Api")
            .GetResult();

        Assert.True(result.IsSuccessful);
    }

    [Fact]
    public void Governance_MustNotDependOn_RetrievalIngestionInfrastructureOrApi()
    {
        var result = Types.InAssembly(typeof(Policy).Assembly)
            .ShouldNot()
            .HaveDependencyOnAny(
                "AuraMarket.Retrieval",
                "AuraMarket.Ingestion",
                "AuraMarket.Infrastructure",
                "AuraMarket.Api")
            .GetResult();

        Assert.True(result.IsSuccessful);
    }

    [Fact]
    public void RetrievalRepository_QueriesActivePolicyVersionsView_AndNeverStandalonePolicyVersions()
    {
        var repoRoot = FindRepoRoot();
        var path = Path.Combine(
            repoRoot,
            "src",
            "AuraMarket.Infrastructure",
            "Persistence",
            "RetrievalRepository.cs");
        Assert.True(File.Exists(path), $"Expected RetrievalRepository.cs at '{path}'.");

        var source = File.ReadAllText(path);
        var withoutComments = StripComments(source);

        Assert.Contains("active_policy_versions", withoutComments, StringComparison.Ordinal);
        Assert.DoesNotMatch(StandalonePolicyVersionsRegex(), withoutComments);
        Assert.DoesNotMatch(NonActivePolicyVersionsRegex(), withoutComments);
    }

    [Fact]
    public void IndexingWorker_MustNotDependOn_PolicyGovernanceService()
    {
        var repoRoot = FindRepoRoot();
        var path = Path.Combine(
            repoRoot,
            "src",
            "AuraMarket.Ingestion",
            "Workers",
            "IndexingWorker.cs");
        Assert.True(File.Exists(path), $"Expected IndexingWorker.cs at '{path}'.");

        var source = File.ReadAllText(path);
        Assert.DoesNotContain("AuraMarket.Governance.Services", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PolicyGovernanceService", source, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AuraMarket.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate AuraMarket.sln above '{AppContext.BaseDirectory}'.");
    }

    private static string StripComments(string source)
    {
        var withoutLineComments = LineCommentRegex().Replace(source, string.Empty);
        return BlockCommentRegex().Replace(withoutLineComments, string.Empty);
    }

    [GeneratedRegex(@"(?<![a-zA-Z0-9_])policy_versions(?![a-zA-Z0-9_])")]
    private static partial Regex StandalonePolicyVersionsRegex();

    [GeneratedRegex(@"(?<!active_)policy_versions\b")]
    private static partial Regex NonActivePolicyVersionsRegex();

    [GeneratedRegex(@"^\s*//.*$", RegexOptions.Multiline)]
    private static partial Regex LineCommentRegex();

    [GeneratedRegex(@"/\*[\s\S]*?\*/")]
    private static partial Regex BlockCommentRegex();
}
