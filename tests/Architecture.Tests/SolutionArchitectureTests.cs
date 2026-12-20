using System.Reflection;
using BuildingBlocks.Application;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using NetArchTest.Rules;
using Shouldly;
using Xunit;

namespace Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class SolutionArchitectureTests
{
    private static readonly string[] ForbiddenInfrastructureNamespaces =
    [
        "Microsoft.EntityFrameworkCore",
        "Npgsql",
        "RabbitMQ",
        "Microsoft.AspNetCore",
        "Yarp",
        "ModelContextProtocol",
    ];

    [Fact]
    public void BuildingBlocksDomainShouldHaveNoExternalDependencies()
    {
        var assembly = typeof(Entity<>).Assembly;

        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOnAny(
                "BuildingBlocks.Application",
                "BuildingBlocks.Infrastructure",
                "BuildingBlocks.Mcp",
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "RabbitMQ",
                "FluentValidation",
                "Microsoft.AspNetCore")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(FormatFailingTypes(result));
    }

    [Fact]
    public void BuildingBlocksApplicationShouldNotDependOnPersistenceOrMessaging()
    {
        var assembly = typeof(DependencyInjection).Assembly;

        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOnAny(ForbiddenInfrastructureNamespaces)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(FormatFailingTypes(result));
    }

    [Fact]
    public void BuildingBlocksContractsShouldHaveNoInfrastructureOrModuleDependencies()
    {
        var assembly = typeof(IIntegrationEvent).Assembly;

        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOnAny(ForbiddenInfrastructureNamespaces)
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(FormatFailingTypes(result));
    }

    [Fact]
    public void CoreModuleShouldMaintainStrictLayerAndModuleIsolation()
    {
        AssertModuleLayerIsolation(
            typeof(Core.Domain.Workspace).Assembly,
            typeof(Core.Application.Features.CreateWorkspace.CreateWorkspaceCommand).Assembly,
            typeof(Core.Infrastructure.Persistence.CoreDbContext).Assembly,
            typeof(Core.Host.Mcp.CoreMcpTools).Assembly,
            "Finance",
            "Pantry");
    }

    [Fact]
    public void FinanceModuleShouldMaintainStrictLayerAndModuleIsolation()
    {
        AssertModuleLayerIsolation(
            typeof(Finance.Domain.Expense).Assembly,
            typeof(Finance.Application.Features.RecordExpense.RecordExpenseCommand).Assembly,
            typeof(Finance.Infrastructure.Persistence.FinanceDbContext).Assembly,
            typeof(Finance.Host.Mcp.FinanceMcpTools).Assembly,
            "Core",
            "Pantry");
    }

    [Fact]
    public void PantryModuleShouldMaintainStrictLayerAndModuleIsolation()
    {
        AssertModuleLayerIsolation(
            typeof(Pantry.Domain.HouseholdItem).Assembly,
            typeof(Pantry.Application.Features.UpsertPantryItems.UpsertPantryItemsCommand).Assembly,
            typeof(Pantry.Infrastructure.Persistence.PantryDbContext).Assembly,
            typeof(Pantry.Host.Mcp.PantryMcpTools).Assembly,
            "Core",
            "Finance");
    }

    [Fact]
    public void GatewayShouldHaveNoDatabaseOrModuleDependencies()
    {
        var assembly = typeof(Gateway.Mcp.McpFederationRouter).Assembly;

        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Core",
                "Finance",
                "Pantry",
                "Microsoft.EntityFrameworkCore",
                "Npgsql",
                "RabbitMQ")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(FormatFailingTypes(result));
    }

    [Fact]
    public void ApplicationHandlersShouldResideInFeaturesNamespace()
    {
        var assemblies = new[]
        {
            typeof(Core.Application.Features.CreateWorkspace.CreateWorkspaceCommand).Assembly,
            typeof(Finance.Application.Features.RecordExpense.RecordExpenseCommand).Assembly,
            typeof(Pantry.Application.Features.UpsertPantryItems.UpsertPantryItemsCommand).Assembly,
        };

        foreach (var asm in assemblies)
        {
            var result = Types.InAssembly(asm)
                .That()
                .ImplementInterface(typeof(BuildingBlocks.Application.Abstractions.IRequestHandler<,>))
                .Should()
                .ResideInNamespaceContaining(".Features.")
                .GetResult();

            result.IsSuccessful.ShouldBeTrue(FormatFailingTypes(result));
        }
    }

    internal static void AssertModuleLayerIsolation(
        Assembly domainAssembly,
        Assembly applicationAssembly,
        Assembly infrastructureAssembly,
        Assembly hostAssembly,
        params string[] otherModulePrefixes)
    {
        var domainForbidden = new List<string>
        {
            applicationAssembly.GetName().Name!,
            infrastructureAssembly.GetName().Name!,
            hostAssembly.GetName().Name!,
            "Microsoft.EntityFrameworkCore",
            "Npgsql",
            "RabbitMQ",
            "FluentValidation",
            "Microsoft.AspNetCore",
            "ModelContextProtocol",
        };
        domainForbidden.AddRange(otherModulePrefixes);

        var domainCheck = Types.InAssembly(domainAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(domainForbidden.ToArray())
            .GetResult();

        domainCheck.IsSuccessful.ShouldBeTrue(FormatFailingTypes(domainCheck));

        var appForbidden = new List<string>
        {
            infrastructureAssembly.GetName().Name!,
            hostAssembly.GetName().Name!,
            "Microsoft.EntityFrameworkCore",
            "Npgsql",
            "RabbitMQ",
            "Microsoft.AspNetCore",
            "ModelContextProtocol",
        };
        appForbidden.AddRange(otherModulePrefixes);

        var appCheck = Types.InAssembly(applicationAssembly)
            .ShouldNot()
            .HaveDependencyOnAny(appForbidden.ToArray())
            .GetResult();

        appCheck.IsSuccessful.ShouldBeTrue(FormatFailingTypes(appCheck));

        var moduleAssemblies = new[] { domainAssembly, applicationAssembly, infrastructureAssembly, hostAssembly };
        foreach (var asm in moduleAssemblies)
        {
            var crossModuleCheck = Types.InAssembly(asm)
                .ShouldNot()
                .HaveDependencyOnAny(otherModulePrefixes)
                .GetResult();

            crossModuleCheck.IsSuccessful.ShouldBeTrue(
                $"Cross-module violation in {asm.GetName().Name}: {FormatFailingTypes(crossModuleCheck)}");
        }
    }

    private static string FormatFailingTypes(TestResult result) =>
        result.FailingTypeNames is { Count: > 0 }
            ? $"Violating types: {string.Join(", ", result.FailingTypeNames)}"
            : "None";
}
