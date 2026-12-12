using AuraMarket.Governance.Entities;
using AuraMarket.Retrieval.Models;
using NetArchTest.Rules;

namespace AuraMarket.Governance.Tests;

public sealed class ArchitectureTests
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
}
