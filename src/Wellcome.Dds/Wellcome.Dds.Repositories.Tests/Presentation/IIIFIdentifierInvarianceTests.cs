using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DlcsWebClient.Config;
using FakeItEasy;
using FluentAssertions;
using IIIF.Serialisation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using Wellcome.Dds.AssetDomain.DigitalObjects;
using Wellcome.Dds.AssetDomain.Dlcs;
using Wellcome.Dds.AssetDomainRepositories.Mets;
using Wellcome.Dds.AssetDomainRepositories.Storage.FileSystem;
using Wellcome.Dds.Catalogue;
using Wellcome.Dds.Common;
using Wellcome.Dds.IIIFBuilding;
using Wellcome.Dds.Repositories.Presentation;
using Xunit;

namespace Wellcome.Dds.Repositories.Tests.Presentation
{
    /// <summary>
    /// RFC 085 and RFC 091: the preservation identifier stays the canonical IIIF identifier for good,
    /// so the URIs the DDS publishes for an item that exists today must not change when the catalogue
    /// behind it does (Sierra to Folio, CALM to Axiell), or when the DDS learns a new form of
    /// identifier (the Folio instance HRID).
    ///
    /// These tests run the real IIIFBuilder over METS from the file system (the fixtures of
    /// Wellcome.Dds.AssetDomainRepositories.Tests). For each item they take the URIs that carry the
    /// item's identifier from everything that is built, IIIF Presentation 3 and 2: Manifest,
    /// Collection, Canvas, Range and annotation ids, image services and thumbnails, text, ALTO, PDF
    /// and search services.
    ///
    ///  - Recorded_Uris_Are_Still_Published checks that every URI recorded for the item in ExpectedUris
    ///    is still built. A change that moves or drops a URI fails; a change that adds one does not.
    ///    It runs with the parse-only identity service, and with the database-backed one that
    ///    production uses, holding rows as production stores them today.
    ///  - Volumes_Without_Stored_Rows_Are_Still_Published and Volume_Without_A_Stored_Row_Takes_After_Its_Package
    ///    cover a volume that is asked for before it has a row of its own, when only its package has one.
    ///  - Identity_Says_Where_The_Files_Are checks the facts about each item that decide which storage
    ///    space it is read from. The build cannot see these, because the fixtures are on the file system.
    ///  - Uris_Do_Not_Depend_On_The_Stored_Source builds each item from stored rows whose Source has
    ///    been changed. How METS is read depends on what generated it, not on the catalogue system.
    ///  - Uris_Do_Not_Depend_On_The_Catalogue_Work builds each item against a Work as the catalogue
    ///    gives it today and as it will after the migration. It is a tripwire for a published URI
    ///    being taken from the Work; the fake Works have no subjects or archive hierarchy, so links
    ///    that are meant to follow the Work are not exercised.
    ///
    /// Three fixtures are synthetic archive references shaped like other kinds of identifier. They
    /// are there to fail if such a reference stops being treated as born-digital.
    ///
    /// What is recorded: only URIs containing the item's identifier, with the pixel size taken out of
    /// image URLs (sizes come from the DLCS in production), and without the #tracking, #timestamp and
    /// #accesscontrolhints service ids, which hang off the Manifest id and are not ids anyone links to.
    /// The lists were generated from this code on 2026-12-10. Those for b30074976, b16675630, b30777537,
    /// ARTCOO/B/15 and PPHTH/B/2/89/8/11 were compared with what production served that day (see the
    /// pull request that added them). The others record what this code builds from the fixture; some of
    /// those fixtures are older than what production now serves.
    ///
    /// To record a list for a new fixture, or after a deliberate change, set DDS_RECORD_EXPECTED_URIS to
    /// any directory and run these tests. Each list is written there as {item}.received.txt. Nothing
    /// is ever compared with a received file: copy it over the one in ExpectedUris once you have read the diff.
    ///
    /// To add an item keyed on a Folio instance HRID: add its METS to the fixtures, add it to Fixtures
    /// with a new Kind, give that Kind its Works and its stored rows, and add its forms to
    /// Each_Form_Of_Identifier_Gives_Todays_Manifest_Id. Check its recorded list by hand against
    /// RFC 091: a list recorded from new code only says what that code does. A good check is to copy
    /// a b number fixture, rename its identifiers to the HRID, and confirm the two recorded lists are
    /// the same apart from the identifier.
    /// </summary>
    public class IIIFIdentifierInvarianceTests
    {
        private const string Host = "https://iiif.wellcomecollection.org";
        private const string ApiWorkTemplate = "https://api.wellcomecollection.org/catalogue/v2/works";
        private const string RecordVariable = "DDS_RECORD_EXPECTED_URIS";

        public enum Kind
        {
            /// <summary>Digitised through Goobi and keyed on a Sierra b number</summary>
            GoobiBNumber,

            /// <summary>Born-digital, through Archivematica, keyed on an archive reference</summary>
            BornDigital
        }

        public class Fixture
        {
            public Fixture(string package, Kind kind, params string[] volumes)
            {
                Package = package;
                Kind = kind;
                Volumes = volumes;
            }

            public string Package { get; }
            public Kind Kind { get; }

            /// <summary>Volume identifiers, for a package with more than one manifestation</summary>
            public string[] Volumes { get; }

            public string PathElementSafe => Package.Replace('/', '_');
            public override string ToString() => Package;
        }

        private static readonly Fixture[] Fixtures =
        {
            // video and transcript as two manifestations
            new Fixture("b16675630", Kind.GoobiBNumber, "b16675630_0001", "b16675630_0002"),
            new Fixture("b17523552", Kind.GoobiBNumber),
            new Fixture("b22488522", Kind.GoobiBNumber),
            new Fixture("b2914615x", Kind.GoobiBNumber),
            new Fixture("b30074976", Kind.GoobiBNumber), // book
            new Fixture("b30496020", Kind.GoobiBNumber),
            new Fixture("b30496160", Kind.GoobiBNumber),
            new Fixture("b30655729", Kind.GoobiBNumber),
            new Fixture("b30655730", Kind.GoobiBNumber),
            // book in three volumes
            new Fixture("b30777537", Kind.GoobiBNumber, "b30777537_0001", "b30777537_0002", "b30777537_0003"),
            new Fixture("b31630327", Kind.GoobiBNumber),
            new Fixture("b32494361", Kind.GoobiBNumber),
            new Fixture("b16677298", Kind.GoobiBNumber), // clinical images access condition
            new Fixture("b18530692", Kind.GoobiBNumber), // restricted images
            // Chemist and Druggist: one volume, whose METS holds all 26 of its issues (b19974760_233_0004 ...);
            // the anchor is trimmed to that volume
            new Fixture("b19974760", Kind.GoobiBNumber, "b19974760_233"),
            new Fixture("ARTCOO/B/15", Kind.BornDigital),
            new Fixture("PPHTH/B/2/89/8/11", Kind.BornDigital),
            new Fixture("GRLDUR/A/6a", Kind.BornDigital), // files in folders two deep: RMD/C/SOURCE.DOC
            // Synthetic: archive references shaped like other kinds of identifier
            new Fixture("BTEST/1/2", Kind.BornDigital),  // starts with b, like a b number
            new Fixture("INTEST/1/2", Kind.BornDigital), // starts with in, like a Folio instance HRID
            new Fixture("MSTEST9999", Kind.BornDigital)  // no slash, like a b number or an HRID
        };

        public static IEnumerable<object[]> Packages => Fixtures.Select(f => new object[] { f.Package });

        public static IEnumerable<object[]> PackagesWithEachIdentityService =>
            from fixture in Fixtures
            from persisted in new[] { false, true }
            select new object[] { fixture.Package, persisted };

        private static Fixture FixtureFor(string package) => Fixtures.Single(f => f.Package == package);

        private readonly IOptions<DdsOptions> ddsOptions;
        private readonly IOptions<DlcsOptions> dlcsOptions;
        private readonly UriPatterns uriPatterns;
        private readonly string fixtureDirectory;

        public IIIFIdentifierInvarianceTests()
        {
            fixtureDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FileSystemMetsFixtures");
            // as production
            ddsOptions = Options.Create(new DdsOptions
            {
                LinkedDataDomain = Host,
                WellcomeCollectionApi = "https://api.wellcomecollection.org",
                ApiWorkTemplate = ApiWorkTemplate,
                // production asks the DLCS for thumbnail sizes over HTTP; sizes are not identifiers
                UseDlcsForThumbSizes = false
            });
            dlcsOptions = Options.Create(new DlcsOptions
            {
                ResourceEntryPoint = Host + "/",
                SizeModel = DlcsSizeModel.Explicit
            });
            uriPatterns = new UriPatterns(ddsOptions);
        }

        private static IIdentityService ParsingService() =>
            new ParsingIdentityService(new MemoryCache(new MemoryCacheOptions()));

        /// <summary>
        /// The identity service production uses, over an in-memory database holding a row for each
        /// fixture package and volume.
        /// </summary>
        private static IIdentityService PersistedService() => PersistedService(Fixtures.SelectMany(StoredRows));

        private static IIdentityService PersistedService(IEnumerable<DdsIdentity> rows)
        {
            var dbName = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            services.AddDbContext<DdsContext>(o => o.UseInMemoryDatabase(dbName));
            var provider = services.BuildServiceProvider();

            var options = new DbContextOptionsBuilder<DdsContext>().UseInMemoryDatabase(dbName).Options;
            using (var ctx = new DdsContext(options))
            {
                ctx.Identities.AddRange(rows);
                ctx.SaveChanges();
            }

            return new PersistedIdentityService(
                NullLogger<PersistedIdentityService>.Instance,
                new MemoryCache(new MemoryCacheOptions()),
                provider.GetRequiredService<IServiceScopeFactory>(),
                null, // storage service is only used on the write path
                A.Fake<ICatalogue>(),
                Options.Create(new DdsOptions()));
        }

        private const string StoredCatalogueId = "cfdbabvm";

        /// <summary>
        /// Rows as the identities table in production holds them in December 2026, copied in shape from
        /// b2874391x (a package and its volumes) and PPJLE/A/5/3 (born-digital).
        ///
        /// These are written out as literal values on purpose, and must not be built with the parser or
        /// with the constants in Wellcome.Dds.Common: the point is that rows written by today's code
        /// are read correctly by tomorrow's. If a constant changes, these rows do not.
        /// </summary>
        private static IEnumerable<DdsIdentity> StoredRows(Fixture fixture)
        {
            var stored = new DateTime(2026, 10, 2, 13, 53, 45, DateTimeKind.Utc);
            switch (fixture.Kind)
            {
                case Kind.GoobiBNumber:
                    yield return new DdsIdentity
                    {
                        LowerCaseValue = fixture.Package,
                        Value = fixture.Package,
                        PackageIdentifier = fixture.Package,
                        PackageIdentifierPathElementSafe = fixture.Package,
                        PathElementSafe = fixture.Package,
                        StorageSpace = "digitised",
                        Generator = "goobi",
                        Source = "sierra",
                        CatalogueId = StoredCatalogueId,
                        VolumePart = null,
                        IssuePart = null,
                        IsPackageLevelIdentifier = true,
                        Level = "package",
                        Created = stored,
                        Updated = stored,
                        FromGenerator = true,
                        StorageSpaceValidated = true,
                        SourceValidated = false
                    };
                    foreach (var volume in fixture.Volumes)
                    {
                        yield return new DdsIdentity
                        {
                            LowerCaseValue = volume,
                            Value = volume,
                            PackageIdentifier = fixture.Package,
                            PackageIdentifierPathElementSafe = fixture.Package,
                            PathElementSafe = volume,
                            StorageSpace = "digitised",
                            Generator = "goobi",
                            Source = "sierra",
                            CatalogueId = StoredCatalogueId,
                            VolumePart = volume, // the whole volume identifier, not the suffix
                            IssuePart = null,
                            IsPackageLevelIdentifier = false,
                            Level = "volume",
                            Created = stored,
                            Updated = stored,
                            FromGenerator = true,
                            StorageSpaceValidated = true,
                            SourceValidated = false
                        };
                    }
                    break;

                case Kind.BornDigital:
                    yield return new DdsIdentity
                    {
                        LowerCaseValue = fixture.Package.ToLowerInvariant(),
                        Value = fixture.Package,
                        PackageIdentifier = fixture.Package,
                        PackageIdentifierPathElementSafe = fixture.PathElementSafe,
                        PathElementSafe = fixture.PathElementSafe,
                        StorageSpace = "born-digital",
                        Generator = "archivematica",
                        Source = "calm",
                        CatalogueId = StoredCatalogueId,
                        VolumePart = null,
                        IssuePart = null,
                        IsPackageLevelIdentifier = true,
                        Level = "package",
                        Created = stored,
                        Updated = stored,
                        FromGenerator = true,
                        StorageSpaceValidated = true,
                        SourceValidated = false
                    };
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(fixture), fixture.Kind, "No stored rows for this kind");
            }
        }

        private IIIFBuilder MakeBuilder(IIdentityService identityService)
        {
            var metsRepository = new MetsRepository(
                new FileSystemWorkStorageFactory(fixtureDirectory),
                new NullLogger<MetsRepository>(),
                ddsOptions,
                identityService);

            var dds = A.Fake<IDds>();
            A.CallTo(() => dds.GetManifestationMetadata(A<DdsIdentity>._))
                .ReturnsLazily((DdsIdentity id) =>
                    new ManifestationMetadata(id, new List<Manifestation>(), new List<Metadata>()));
            A.CallTo(() => dds.GetManifestationsForChildren(A<string>._))
                .Returns(new List<Manifestation>());

            return new IIIFBuilder(
                dds,
                metsRepository,
                // an unconfigured fake returns no delivered files: nothing has been registered with the DLCS
                A.Fake<IDigitalObjectRepository>(),
                A.Fake<ICatalogue>(),
                ddsOptions,
                dlcsOptions,
                uriPatterns,
                new NullLogger<IIIFBuilder>(),
                // not called: DdsOptions.UseDlcsForThumbSizes is off
                new ThumbnailSizeDecorator(new ExternalIIIFReader(
                    new NullLogger<ExternalIIIFReader>(), new HttpClient(), dlcsOptions)),
                identityService);
        }

        /// <summary>
        /// The Work as the catalogue API gives it today: mastered in Sierra, or in CALM for born-digital.
        /// </summary>
        private static Work WorkBeforeMigration(Fixture fixture)
        {
            switch (fixture.Kind)
            {
                case Kind.GoobiBNumber:
                    return new Work
                    {
                        Id = "a2239muq",
                        Title = "A work catalogued in Sierra",
                        WorkType = new LabelledEntity { Id = "a", Label = "Books" },
                        Identifiers = new[]
                        {
                            MakeIdentifier("sierra-system-number", fixture.Package),
                            MakeIdentifier("sierra-identifier", fixture.Package.Substring(1, 7)),
                            MakeIdentifier("mets", fixture.Package)
                        }
                    };
                case Kind.BornDigital:
                    return new Work
                    {
                        Id = "b6cu5v7k",
                        Title = "An archive item catalogued in CALM",
                        ReferenceNumber = fixture.Package,
                        WorkType = new LabelledEntity { Id = "h", Label = "Archives and manuscripts" },
                        Identifiers = new[]
                        {
                            MakeIdentifier("calm-record-id", "0f3b1a52-8e0c-4a8f-9f0a-6f6f2f1f6c11"),
                            MakeIdentifier("calm-ref-no", fixture.Package),
                            MakeIdentifier("mets", fixture.Package.ToLowerInvariant())
                        }
                    };
                default:
                    throw new ArgumentOutOfRangeException(nameof(fixture), fixture.Kind, "No Work for this kind");
            }
        }

        /// <summary>
        /// The same item after the migration: mastered in Folio, or in Axiell Collections for born-digital.
        /// Everything the catalogue could change is changed, including the work id, which RFC 083 says will
        /// in fact be kept.
        /// </summary>
        private static Work WorkAfterMigration(Fixture fixture)
        {
            switch (fixture.Kind)
            {
                case Kind.GoobiBNumber:
                    return new Work
                    {
                        Id = "zzfolio9",
                        Title = "The same work, now catalogued in Folio",
                        WorkType = new LabelledEntity { Id = "a", Label = "Books" },
                        Identifiers = new[]
                        {
                            MakeIdentifier("folio-instance", "5b0a7c3e-0f0e-4c1c-9d39-1f3f4f0c2a11"),
                            MakeIdentifier("folio-instance-hrid", "in00008747836"),
                            MakeIdentifier("mets", fixture.Package)
                        }
                    };
                case Kind.BornDigital:
                    return new Work
                    {
                        Id = "zzaxiel9",
                        Title = "The same archive item, now catalogued in Axiell Collections",
                        ReferenceNumber = fixture.Package,
                        WorkType = new LabelledEntity { Id = "h", Label = "Archives and manuscripts" },
                        Identifiers = new[]
                        {
                            MakeIdentifier("axiell-guid", "7a1d6c40-52f1-4a56-8d0e-3c2b1a0f9e88"),
                            MakeIdentifier("axiell-collections-ref-no", fixture.Package),
                            MakeIdentifier("mets", fixture.Package.ToLowerInvariant())
                        }
                    };
                default:
                    throw new ArgumentOutOfRangeException(nameof(fixture), fixture.Kind, "No Work for this kind");
            }
        }

        private static Identifier MakeIdentifier(string type, string value) => new Identifier
        {
            IdentifierType = new LabelledEntity { Id = type, Label = type },
            Value = value
        };

        /// <summary>
        /// Everything built for the package, as the workflow builds it: all the IIIF 3 resources, then
        /// the IIIF 2 ones where the package can be converted. Keyed by where each resource is stored
        /// (v3/b30777537_0001), with the URIs in it that carry the item's identifier.
        /// </summary>
        private static async Task<Dictionary<string, List<string>>> BuildAndListUris(
            IIdentityService identityService, IIIFBuilder builder, Fixture fixture, string requestedAs, Work work)
        {
            var ddsId = identityService.GetIdentity(requestedAs);
            var iiif3 = await builder.BuildAllManifestations(ddsId, work);
            iiif3.Outcome.Should().Be(BuildOutcome.Success, iiif3.Message);
            var uris = new Dictionary<string, List<string>>();
            AddUris(uris, iiif3, fixture);
            if (iiif3.MayBeConvertedToV2)
            {
                var iiif2 = builder.BuildLegacyManifestations(ddsId, iiif3);
                iiif2.Outcome.Should().Be(BuildOutcome.Success, iiif2.Message);
                AddUris(uris, iiif2, fixture);
            }
            return uris;
        }

        private static void AddUris(Dictionary<string, List<string>> uris, MultipleBuildResult results, Fixture fixture)
        {
            foreach (var result in results)
            {
                result.Outcome.Should().Be(BuildOutcome.Success, result.Message);
                var json = (JContainer) JToken.Parse(result.IIIFResource.AsJson());
                uris[result.GetStorageKey()] = json.DescendantsAndSelf()
                    .OfType<JValue>()
                    .Where(v => v.Type == JTokenType.String)
                    .Select(v => v.Value<string>())
                    .Where(v => CarriesIdentifier(v, fixture))
                    .Select(WithoutPixelSize)
                    .Distinct()
                    .ToList();
            }
        }

        /// <summary>
        /// An absolute URI with the item's identifier in it, in either form. Everything else (contexts,
        /// profiles, licences, the logo, the Work's page) says nothing about the item's identity.
        /// </summary>
        private static bool CarriesIdentifier(string value, Fixture fixture) =>
            (value.StartsWith("https://") || value.StartsWith("http://"))
            && (value.Contains(fixture.Package) || value.Contains(fixture.PathElementSafe))
            && !ServiceIdFragments.Any(value.EndsWith);

        // ids of services in the Manifest that only exist as a fragment of the Manifest's own id
        private static readonly string[] ServiceIdFragments = { "#tracking", "#timestamp", "#accesscontrolhints" };

        private static readonly Regex PixelSize = new Regex("/full/!?[0-9]*,[0-9]*/");

        private static string WithoutPixelSize(string uri) => PixelSize.Replace(uri, "/full/SIZE/");

        private const string StorageKeyPrefix = "# ";

        private static IEnumerable<string> AsLines(Dictionary<string, List<string>> uris) =>
            uris.SelectMany(kvp => new[] { StorageKeyPrefix + kvp.Key }.Concat(kvp.Value));

        private static Dictionary<string, List<string>> ReadRecorded(Fixture fixture)
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ExpectedUris", fixture.PathElementSafe + ".txt");
            File.Exists(path).Should().BeTrue(
                $"there should be a recorded list for {fixture.Package}; to make one, set {RecordVariable}");
            var recorded = new Dictionary<string, List<string>>();
            List<string> current = null;
            foreach (var line in File.ReadAllLines(path).Where(l => l.Length > 0))
            {
                if (line.StartsWith(StorageKeyPrefix))
                {
                    current = new List<string>();
                    recorded[line.Substring(StorageKeyPrefix.Length)] = current;
                }
                else
                {
                    current.Add(line);
                }
            }
            return recorded;
        }

        /// <summary>
        /// Write what was built to {item}.received.txt, for a person to compare with the recorded list.
        /// Never read back by the tests.
        /// </summary>
        private static void WriteReceivedIfAsked(Fixture fixture, Dictionary<string, List<string>> uris)
        {
            var directory = Environment.GetEnvironmentVariable(RecordVariable);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                File.WriteAllLines(Path.Combine(directory, fixture.PathElementSafe + ".received.txt"), AsLines(uris));
            }
        }

        [Theory]
        [MemberData(nameof(PackagesWithEachIdentityService))]
        public async Task Recorded_Uris_Are_Still_Published(string package, bool persistedIdentityService)
        {
            // Arrange
            var fixture = FixtureFor(package);
            var identityService = persistedIdentityService ? PersistedService() : ParsingService();
            var builder = MakeBuilder(identityService);
            // Only a stored row knows the true casing of an archive reference, so with the database the item
            // is asked for as it might arrive in a URL: lower case, underscores for slashes.
            var requestedAs = persistedIdentityService ? fixture.PathElementSafe.ToLowerInvariant() : fixture.Package;

            // Act
            var uris = await BuildAndListUris(identityService, builder, fixture, requestedAs, WorkAfterMigration(fixture));
            if (!persistedIdentityService)
            {
                WriteReceivedIfAsked(fixture, uris);
            }

            // Assert
            ShouldPublishWhatIsRecorded(uris, fixture);
        }

        private static void ShouldPublishWhatIsRecorded(Dictionary<string, List<string>> uris, Fixture fixture)
        {
            var recorded = ReadRecorded(fixture);
            recorded.Should().NotBeEmpty();
            uris.Keys.Should().Contain(recorded.Keys, "every resource recorded should still be built and stored under the same key");
            foreach (var (storageKey, recordedUris) in recorded)
            {
                recordedUris.Should().NotBeEmpty();
                uris[storageKey].Should().Contain(recordedUris, $"every URI recorded for {storageKey} should still be published");
            }
        }

        /// <summary>
        /// Nothing that is built depends on which catalogue system the identity says the item came
        /// from. What decides how the METS is read is which system generated it. So the stored Source
        /// can be given a new value, as it may be when Sierra goes, without changing a URI.
        /// </summary>
        [Theory]
        [MemberData(nameof(Packages))]
        public async Task Uris_Do_Not_Depend_On_The_Stored_Source(string package)
        {
            // Arrange
            var fixture = FixtureFor(package);
            var rows = Fixtures.SelectMany(StoredRows).ToList();
            foreach (var row in rows)
            {
                row.Source = "some-other-system";
            }
            var identityService = PersistedService(rows);
            var builder = MakeBuilder(identityService);

            // Act
            var uris = await BuildAndListUris(
                identityService, builder, fixture, fixture.PathElementSafe.ToLowerInvariant(), WorkAfterMigration(fixture));

            // Assert
            ShouldPublishWhatIsRecorded(uris, fixture);
        }

        public static IEnumerable<object[]> PackagesWithVolumes =>
            Fixtures.Where(f => f.Volumes.Length > 0).Select(f => new object[] { f.Package });

        /// <summary>
        /// A volume can be asked for before it has a row of its own: its row is only written once the
        /// package's METS has been read. Until then it is worked out from its package's row.
        /// </summary>
        [Theory]
        [MemberData(nameof(PackagesWithVolumes))]
        public async Task Volumes_Without_Stored_Rows_Are_Still_Published(string package)
        {
            // Arrange
            var fixture = FixtureFor(package);
            var packageRowOnly = StoredRows(fixture).Where(row => row.IsPackageLevelIdentifier);
            var identityService = PersistedService(packageRowOnly);
            var builder = MakeBuilder(identityService);

            // Act
            var uris = await BuildAndListUris(identityService, builder, fixture, fixture.Package, WorkAfterMigration(fixture));

            // Assert
            ShouldPublishWhatIsRecorded(uris, fixture);
        }

        /// <summary>
        /// Where a volume's files are is a fact about its package, held in the package's row, and not
        /// something to work out from the shape of the volume's identifier. The package row here says
        /// something the parser would not guess for a b number, so that a volume which ignores its
        /// package is found out. (RFC 091 allows for b numbers that do not come through Goobi.)
        /// </summary>
        [Fact]
        public void Volume_Without_A_Stored_Row_Takes_After_Its_Package()
        {
            // Arrange
            var packageRow = StoredRows(FixtureFor("b30777537")).Single(row => row.IsPackageLevelIdentifier);
            packageRow.StorageSpace = "born-digital";
            packageRow.Generator = "archivematica";
            var identityService = PersistedService(new[] { packageRow });

            // Act
            var volume = identityService.GetIdentity("b30777537_0001");

            // Assert
            volume.Value.Should().Be("b30777537_0001");
            volume.PackageIdentifier.Should().Be("b30777537");
            volume.IsPackageLevelIdentifier.Should().BeFalse();
            volume.StorageSpace.Should().Be("born-digital");
            volume.Generator.Should().Be("archivematica");
            volume.Source.Should().Be("sierra");
            volume.FromGenerator.Should().BeTrue();
        }

        [Theory]
        [MemberData(nameof(PackagesWithEachIdentityService))]
        public void Identity_Says_Where_The_Files_Are(string package, bool persistedIdentityService)
        {
            // Arrange
            var fixture = FixtureFor(package);
            var identityService = persistedIdentityService ? PersistedService() : ParsingService();
            var identifiers = new[] { fixture.Package }.Concat(fixture.Volumes);

            foreach (var identifier in identifiers)
            {
                // Act
                var identity = identityService.GetIdentity(identifier);

                // Assert
                identity.Value.Should().Be(identifier);
                identity.PackageIdentifier.Should().Be(fixture.Package);
                identity.IsPackageLevelIdentifier.Should().Be(identifier == fixture.Package);
                switch (fixture.Kind)
                {
                    case Kind.GoobiBNumber:
                        // Literals, as the storage service names its spaces.
                        // This holds for the parser alone too, because today the parser guesses where a
                        // b number is stored. If the parser is deliberately changed to stop guessing
                        // (RFC 091), keep this for the database-backed service only.
                        identity.StorageSpace.Should().Be("digitised");
                        identity.Generator.Should().Be("goobi");
                        break;
                    case Kind.BornDigital when persistedIdentityService:
                        identity.StorageSpace.Should().Be("born-digital");
                        identity.Generator.Should().Be("archivematica");
                        break;
                    case Kind.BornDigital:
                        // the parser alone does not claim to know where an archive reference is stored
                        identity.StorageSpace.Should().NotBe("digitised");
                        identity.Generator.Should().NotBe("goobi");
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(package), fixture.Kind, "Nothing is asserted for this kind");
                }
                if (persistedIdentityService)
                {
                    identity.CatalogueId.Should().Be(StoredCatalogueId, "the stored row should be used, not a fresh parse");
                }
            }
        }

        [Theory]
        [MemberData(nameof(Packages))]
        public async Task Uris_Do_Not_Depend_On_The_Catalogue_Work(string package)
        {
            // Arrange
            var fixture = FixtureFor(package);
            var identityService = ParsingService();
            var builder = MakeBuilder(identityService);

            // Act
            var before = await BuildAndListUris(identityService, builder, fixture, fixture.Package, WorkBeforeMigration(fixture));
            var after = await BuildAndListUris(identityService, builder, fixture, fixture.Package, WorkAfterMigration(fixture));

            // Assert
            before.Should().NotBeEmpty();
            AsLines(after).Should().Equal(AsLines(before));
        }

        /// <summary>
        /// The forms an identifier can arrive in all lead to the one Manifest id published today.
        /// An archive reference keeps its slashes (as https://iiif.wellcomecollection.org/presentation/PPHTH/B/2/89/8/11),
        /// and an underscore in one is read as a slash, which is what tells it from a volume of a b number.
        /// </summary>
        [Theory]
        [InlineData("b30074976", "/presentation/b30074976")]
        [InlineData("b3007497", "/presentation/b30074976")] // missing check digit is supplied
        [InlineData("B30074976", "/presentation/b30074976")]
        [InlineData("b2914615x", "/presentation/b2914615x")]
        [InlineData("b30777537_0001", "/presentation/b30777537_0001")]
        [InlineData("B30777537_0001", "/presentation/b30777537_0001")]
        [InlineData("b3077753_0001", "/presentation/b30777537_0001")] // missing check digit, in a volume
        [InlineData("b19974760_233_0024", "/presentation/b19974760_233_0024")] // Chemist and Druggist issue
        [InlineData("PPHTH/B/2/89/8/11", "/presentation/PPHTH/B/2/89/8/11")]
        [InlineData("PPHTH_B_2_89_8_11", "/presentation/PPHTH/B/2/89/8/11")] // as it arrives in a URL path
        [InlineData("ARTCOO/B/15", "/presentation/ARTCOO/B/15")]
        // archive references shaped like other kinds of identifier (synthetic)
        [InlineData("BTEST_1_2", "/presentation/BTEST/1/2")]
        [InlineData("INTEST_1_2", "/presentation/INTEST/1/2")]
        [InlineData("intest_1_2", "/presentation/intest/1/2")]
        [InlineData("IN_1_2", "/presentation/IN/1/2")]
        [InlineData("MSTEST9999", "/presentation/MSTEST9999")]
        public void Each_Form_Of_Identifier_Gives_Todays_Manifest_Id(string identifier, string expectedPath)
        {
            // Arrange
            var identityService = ParsingService();

            // Act
            var identity = identityService.GetIdentity(identifier);

            // Assert
            uriPatterns.Manifest(identity.Value).Should().Be(Host + expectedPath);
        }
    }
}
