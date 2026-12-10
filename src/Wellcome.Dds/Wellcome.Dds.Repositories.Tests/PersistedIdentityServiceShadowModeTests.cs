using System;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.Identifiers;
using Xunit;

namespace Wellcome.Dds.Repositories.Tests;

/// <summary>
/// Dds:IdentifiersApiMode on the identity write path: the path a workflow message takes.
/// </summary>
public class PersistedIdentityServiceShadowModeTests
{
    private const string SearchWorkId = "a2239muq";

    private readonly ICatalogue catalogue = A.Fake<ICatalogue>();
    private readonly IIdentityCrossCheck crossCheck = A.Fake<IIdentityCrossCheck>();

    public PersistedIdentityServiceShadowModeTests()
    {
        A.CallTo(() => catalogue.GetWorkByOtherIdentifier("b30074976")).Returns(new Work { Id = SearchWorkId });
    }

    private PersistedIdentityService GetSut(IdentifiersApiMode mode, IIdentityCrossCheck crossCheckOrNull)
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<DdsContext>(o => o
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        var provider = services.BuildServiceProvider();
        return new WithoutRawSql(
            NullLogger<PersistedIdentityService>.Instance,
            new MemoryCache(new MemoryCacheOptions()),
            provider.GetRequiredService<IServiceScopeFactory>(),
            null, // no storage service: the storage space is left unvalidated, which these tests do not look at
            catalogue,
            Options.Create(new DdsOptions { IdentifiersApiMode = mode }),
            crossCheckOrNull);
    }

    /// <summary>
    /// The write path ends by updating volume and issue rows with raw SQL, which the in-memory
    /// database cannot run. These tests are about what happens before that.
    /// </summary>
    private class WithoutRawSql(
        Microsoft.Extensions.Logging.ILogger<PersistedIdentityService> logger,
        IMemoryCache memoryCache,
        IServiceScopeFactory scopeFactory,
        Wellcome.Dds.AssetDomainRepositories.Mets.StorageServiceClient storageServiceClient,
        ICatalogue catalogue,
        IOptions<DdsOptions> ddsOptions,
        IIdentityCrossCheck crossCheck)
        : PersistedIdentityService(logger, memoryCache, scopeFactory, storageServiceClient, catalogue, ddsOptions, crossCheck)
    {
        protected override int UpdateVolumeAndIssueRows(DdsContext ctx, DdsIdentity package) => 0;
    }

    [Fact]
    public void Shadow_Mode_Cross_Checks_A_Workflow_Message_With_What_The_Search_Gave()
    {
        // Arrange
        var sut = GetSut(IdentifiersApiMode.Shadow, crossCheck);

        // Act
        var identity = sut.GetIdentity("b30074976", Generator.Goobi);

        // Assert
        A.CallTo(() => crossCheck.Check(
                A<DdsIdentity>.That.Matches(i => i.PackageIdentifier == "b30074976"), SearchWorkId))
            .MustHaveHappenedOnceExactly();
        identity.CatalogueId.Should().Be(SearchWorkId);
    }

    [Fact]
    public void Shadow_Mode_Stores_What_The_Search_Gave_Whatever_The_Registry_Says()
    {
        // Arrange
        A.CallTo(() => crossCheck.Check(A<DdsIdentity>._, A<string>._))
            .Returns(new IdentityCrossCheckResult("b30074976")
            {
                Outcome = IdentityCrossCheckOutcome.Disagree,
                RegistryWorkId = "another1"
            });
        var sut = GetSut(IdentifiersApiMode.Shadow, crossCheck);

        // Act
        sut.GetIdentity("b30074976", Generator.Goobi);
        var read = sut.GetIdentity("b30074976");

        // Assert
        read.CatalogueId.Should().Be(SearchWorkId);
        read.Source.Should().Be(Source.Sierra);
    }

    [Fact]
    public void Off_Does_Not_Cross_Check()
    {
        // Arrange
        var sut = GetSut(IdentifiersApiMode.Off, crossCheck);

        // Act
        sut.GetIdentity("b30074976", Generator.Goobi);

        // Assert
        A.CallTo(() => crossCheck.Check(A<DdsIdentity>._, A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public void Off_Is_The_Default()
    {
        new DdsOptions().IdentifiersApiMode.Should().Be(IdentifiersApiMode.Off);
    }

    [Fact]
    public void Shadow_Mode_Does_Nothing_Where_The_Cross_Check_Is_Not_Registered()
    {
        // Arrange - as in the services that do not register the Identifiers API
        var sut = GetSut(IdentifiersApiMode.Shadow, null);

        // Act
        var identity = sut.GetIdentity("b30074976", Generator.Goobi);

        // Assert
        identity.CatalogueId.Should().Be(SearchWorkId);
    }

    [Fact]
    public void Service_Can_Be_Resolved_Where_The_Cross_Check_Is_Not_Registered()
    {
        // Arrange - as Startup does in the IIIF server and the job processor, which do not call AddIdentifiersApi
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddDbContext<DdsContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddSingleton<Wellcome.Dds.AssetDomainRepositories.Mets.StorageServiceClient>(_ => null!);
        services.AddSingleton(catalogue);
        services.AddSingleton(Options.Create(new DdsOptions { IdentifiersApiMode = IdentifiersApiMode.Shadow }));
        services.AddScoped<IIdentityService, PersistedIdentityService>();

        // Act
        using var scope = services.BuildServiceProvider().CreateScope();
        var sut = scope.ServiceProvider.GetRequiredService<IIdentityService>();

        // Assert
        sut.GetIdentity("b30074976").PackageIdentifier.Should().Be("b30074976");
    }

    [Fact]
    public void A_Read_Does_Not_Cross_Check()
    {
        // Arrange
        var sut = GetSut(IdentifiersApiMode.Shadow, crossCheck);

        // Act
        sut.GetIdentity("b30074976");

        // Assert
        A.CallTo(() => crossCheck.Check(A<DdsIdentity>._, A<string>._)).MustNotHaveHappened();
    }
}
