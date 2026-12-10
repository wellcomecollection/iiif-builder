using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wellcome.Dds.AssetDomain;
using Wellcome.Dds.AssetDomain.Dlcs;
using Wellcome.Dds.AssetDomainRepositories.Mets;
using Wellcome.Dds.AssetDomainRepositories.Mets.Model;
using Wellcome.Dds.AssetDomainRepositories.Storage.FileSystem;
using Wellcome.Dds.Common;
using Xunit;
using MetsManifestation = Wellcome.Dds.AssetDomainRepositories.Mets.Model.Manifestation;

namespace Wellcome.Dds.AssetDomainRepositories.Tests.Mets
{
    public class MetsRepositoryTests
    {
        private readonly IWorkStorageFactory workStorageFactory;
        private readonly IIdentityService identityService;
        
        public MetsRepositoryTests()
        {
            var fixtures = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FileSystemMetsFixtures");
            workStorageFactory = new FileSystemWorkStorageFactory(fixtures);
            identityService = new ParsingIdentityService(new MemoryCache(new MemoryCacheOptions()));
        }

        [Fact]
        public async Task Old_Workflow_Video_Yields_Collection()
        {
            var metsRepository = new MetsRepository(
                workStorageFactory, 
                new NullLogger<MetsRepository>(),
                Options.Create(new DdsOptions()),
                identityService);
            var identifier = identityService.GetIdentity("b16675630");
            var b16675630 = await metsRepository.GetAsync(identifier);
            b16675630.Should().BeOfType<Collection>();
            b16675630.Partial.Should().BeFalse();
            var m0 = ((Collection) b16675630).Manifestations[0];
            var m0Identifier = identityService.GetIdentity(m0.Identifier);
            var b16675630_0001 = await metsRepository.GetAsync(m0Identifier);
            b16675630_0001.Should().BeOfType<MetsManifestation>();
            b16675630_0001.Type.Should().Be("Video");
            var mb16675630_0001 = (MetsManifestation) b16675630_0001;
            mb16675630_0001.Partial.Should().BeFalse();
            mb16675630_0001.PosterImage.RelativePath.Should().Be("posters/0055-0000-3718-0000-0-0000-0000-0.jpg");
            var physFile = mb16675630_0001.Sequence[0];
            physFile.Type.Should().Be("page"); // yes.. in METS...
            physFile.RelativePath.Should().Be("objects/0055-0000-3718-0000-0-0000-0000-0.mpg");
            physFile.RelativePosterPath.Should().BeNull();
            physFile.RelativeTranscriptPath.Should().BeNull();
            physFile.RelativeMasterPath.Should().BeNull();
            physFile.RelativeAltoPath.Should().BeNull();
            physFile.AssetMetadata.Should().BeOfType<PremisMetadata>();
            // This property should reflect the access file metadata, not any of the others
            physFile.AssetMetadata.GetFileName().Should().Be("0055-0000-3718-0000-0-0000-0000-0.mpg");
            physFile.AssetMetadata.GetFormatName().Should().Be("MPEG-2 Video Format");
            physFile.AssetMetadata.GetDisplayDuration().Should().Be("14mn 20s");
            
            // old poster image
            mb16675630_0001.PosterImage.Should().BeOfType<StoredFile>();
            mb16675630_0001.PosterImage.RelativePath.Should().Be("posters/0055-0000-3718-0000-0-0000-0000-0.jpg");

        }

        [Fact]
        public async Task New_Workflow_Video_Yields_Multiple_Files()
        {
            var metsRepository = new MetsRepository(
                workStorageFactory, 
                new NullLogger<MetsRepository>(), 
                Options.Create(new DdsOptions()),
                identityService);
            var identifier = identityService.GetIdentity("b30496160");
            var b30496160 = await metsRepository.GetAsync(identifier);
            b30496160.Should().BeOfType<MetsManifestation>();
            b30496160.Partial.Should().BeFalse();
            var mb30496160 = (MetsManifestation) b30496160;
            mb30496160.Type.Should().Be("Video");
            mb30496160.Label.Should().Be("Anaesthesia in the horse, cow, pig, dog and cat.");
            mb30496160.Sequence.Count.Should().Be(1);
            var physFile = mb30496160.Sequence[0];
            physFile.Type.Should().Be("MP4"); // unexpected...
            physFile.RelativePath.Should().Be("objects/b30496160_0002.mp4");
            physFile.RelativePosterPath.Should().Be("objects/b30496160_0001.jpg");
            physFile.RelativeTranscriptPath.Should().Be("objects/b30496160_0004.pdf");
            physFile.RelativeMasterPath.Should().Be("objects/b30496160_0003.mxf");
            physFile.RelativeAltoPath.Should().BeNull();
            physFile.AssetMetadata.Should().BeOfType<PremisMetadata>();
            // This property should reflect the access file metadata, not any of the others
            physFile.AssetMetadata.GetFileName().Should().Be("b30496160_0002.mp4");
            physFile.AssetMetadata.GetFormatName().Should().Be("MPEG-4 Media File");
            physFile.AssetMetadata.GetDisplayDuration().Should().Be("58s");
            
            // we retain physFile.AssetMetadata as the access file's metadata.
            // But we allow access to the assetMetadata of the other files through a new lookup:
            physFile.Files.Count.Should().Be(4);
            
            
            // new poster image
            mb30496160.PosterImage.Should().BeOfType<StoredFile>();
            mb30496160.PosterImage.RelativePath.Should().Be("objects/b30496160_0001.jpg");
            
            // Transcript with metadata
            physFile.Files.Should().Contain(f => f.Use == "TRANSCRIPT");
            var transcript = physFile.Files.Single(f => f.Use == "TRANSCRIPT");
            transcript.ProcessingBehaviour.AssetFamily.Should().Be(AssetFamily.File);
            transcript.RelativePath.Should().Be(physFile.RelativeTranscriptPath);
            transcript.AssetMetadata.GetNumberOfPages().Should().Be(86);



        }

        [Fact]
        public async Task New_Model_Supports_Old_Alto()
        {
            var metsRepository = new MetsRepository(
                workStorageFactory, 
                new NullLogger<MetsRepository>(), 
                Options.Create(new DdsOptions()),
                identityService);
            var identifier = identityService.GetIdentity("b30074976");
            var b30074976 = await metsRepository.GetAsync(identifier);
            var mb30074976 = (MetsManifestation) b30074976;
            mb30074976.PosterImage.Should().BeNull();
            foreach (var physicalFile in mb30074976.Sequence)
            {
                physicalFile.Files.Count.Should().Be(2);
                physicalFile.RelativeAltoPath.Should().NotBeNullOrEmpty();
                physicalFile.RelativeAltoPath.Should().StartWith("alto/");
                var alto = physicalFile.Files.Single(f => f.Use == "ALTO");
                physicalFile.RelativeAltoPath.Should().Be(alto.RelativePath);
            }

        }

        [Fact]
        public async Task Licence_Name_Without_Player_Options_Permits_HighRes_And_Pdf()
        {
            // The b17523552 fixture is the b30074976 monograph with dz "PDM" and player "0", as in the real
            // b17523552 METS. Before licence names were understood this permitted nothing, so the DDS registered
            // its images with maxUnauthorised 1000.
            var metsRepository = new MetsRepository(
                workStorageFactory,
                new NullLogger<MetsRepository>(),
                Options.Create(new DdsOptions()),
                identityService);
            var manifestation = (MetsManifestation) await metsRepository.GetAsync(identityService.GetIdentity("b17523552"));

            manifestation.PermittedOperations.Should().BeEquivalentTo(
                "currentViewAsJpg", "wholeImageHighResAsJpg", "wholeImageLowResAsJpg", "entireDocumentAsPdf");
        }

        [Fact]
        public async Task Player_Options_Take_Precedence_Over_Licence()
        {
            // b30074976 has dz "CC-BY" and player "63"; the player flags decide, which is the only way to get "embed"
            var metsRepository = new MetsRepository(
                workStorageFactory,
                new NullLogger<MetsRepository>(),
                Options.Create(new DdsOptions()),
                identityService);
            var manifestation = (MetsManifestation) await metsRepository.GetAsync(identityService.GetIdentity("b30074976"));

            manifestation.PermittedOperations.Should().Contain("embed").And.Contain("wholeImageHighResAsJpg");
        }

        // The two tests below are about which way MetsRepository reads METS, and no more than that. Such
        // items could not be read from the storage service today: its storage map still goes by whether
        // the identifier is a b number.

        [Fact]
        public async Task A_B_Number_From_Archivematica_Takes_The_Archivematica_Branch()
        {
            // No such item exists today, but RFC 091 allows born-digital material keyed on a b number.
            const string bNumber = "b12345672"; // there is no Goobi METS fixture for this one
            var identifier = Identity(bNumber, Generator.Archivematica, StorageSpace.BornDigital);
            var metsRepository = new MetsRepository(
                new SinglePackageWorkStorageFactory(workStorageFactory, "MSTEST9999"),
                new NullLogger<MetsRepository>(),
                Options.Create(new DdsOptions()),
                identityService);

            var resource = await metsRepository.GetAsync(identifier);

            var manifestation = resource.Should().BeOfType<BornDigitalManifestation>().Subject;
            manifestation.Sequence.Should().NotBeEmpty();
        }

        [Fact]
        public async Task A_Goobi_Package_That_Is_Not_A_B_Number_Takes_The_Goobi_Branch()
        {
            // As an item keyed on a Folio instance HRID will be. Goobi METS for a b number, under another name.
            const string hrid = "in00012345";
            var fixtures = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FileSystemMetsFixtures");
            var renamed = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(renamed);
            try
            {
                File.Copy(Path.Combine(fixtures, "b30074976.xml"), Path.Combine(renamed, $"{hrid}.xml"));
                var metsRepository = new MetsRepository(
                    new FileSystemWorkStorageFactory(renamed),
                    new NullLogger<MetsRepository>(),
                    Options.Create(new DdsOptions()),
                    identityService);

                var resource = await metsRepository.GetAsync(Identity(hrid, Generator.Goobi, StorageSpace.Digitised));

                var manifestation = resource.Should().BeOfType<MetsManifestation>().Subject;
                manifestation.Sequence.Should().NotBeEmpty();
            }
            finally
            {
                Directory.Delete(renamed, true);
            }
        }

        private DdsIdentity Identity(string value, string generator, string storageSpace)
        {
            var parsed = identityService.GetIdentity(value);
            return new DdsIdentity
            {
                Value = parsed.Value,
                LowerCaseValue = parsed.LowerCaseValue,
                PackageIdentifier = parsed.PackageIdentifier,
                PackageIdentifierPathElementSafe = parsed.PackageIdentifierPathElementSafe,
                PathElementSafe = parsed.PathElementSafe,
                Source = parsed.Source,
                Level = parsed.Level,
                IsPackageLevelIdentifier = true,
                Generator = generator,
                StorageSpace = storageSpace
            };
        }

        /// <summary>
        /// Serves one package's files whatever is asked for, so that an identity of one form can be
        /// given METS of another kind.
        /// </summary>
        private class SinglePackageWorkStorageFactory(IWorkStorageFactory inner, string package) : IWorkStorageFactory
        {
            public Task<IWorkStore> GetWorkStore(DdsIdentity identifier)
            {
                return inner.GetWorkStore(ParsingIdentityService.Parse(package));
            }
        }
    }
}