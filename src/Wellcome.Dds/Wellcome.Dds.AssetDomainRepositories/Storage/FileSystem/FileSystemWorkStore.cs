using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Wellcome.Dds.AssetDomain;
using Wellcome.Dds.AssetDomain.Mets;
using Wellcome.Dds.AssetDomainRepositories.Mets.Model;
using Wellcome.Dds.Common;

namespace Wellcome.Dds.AssetDomainRepositories.Storage.FileSystem
{
    public class FileSystemWorkStore : IWorkStore
    {
        private readonly string rootDirectory;
        
        public FileSystemWorkStore(string rootDirectory, string packageIdentifier)
        {
            PackageIdentifier = packageIdentifier;
            this.rootDirectory = rootDirectory;
        }

        public string PackageIdentifier { get; set; }
        
        private string FileUri(string relativePath)
        {
            return Path.Combine(rootDirectory, relativePath);
        }

        public async Task<XmlSource> LoadXmlForPath(string relativePath)
        {
            var path = FileUri(relativePath);
            XElement metsXml = await LoadReadOnly(path);
            return new XmlSource(metsXml, relativePath);
        }
        
        private async Task<XElement> LoadReadOnly(string filePath)
        {
            await using Stream s = File.OpenRead(filePath);
            var xel = await XElement.LoadAsync(s, LoadOptions.None, CancellationToken.None);
            return xel;
        }

        public async Task<XmlSource> LoadXmlForPath(string relativePath, bool useCache)
        {
            // We'll never use a cache implementation here
            return await LoadXmlForPath(relativePath);
        }

        public async Task<XmlSource> LoadXmlForIdentifier(string identifier)
        {
            string relativePath = $"{identifier}.xml";
            return await LoadXmlForPath(relativePath);
        }

        public async Task<XmlSource> LoadRootDocumentXml()
        {
            // Only for born digital
            return await LoadXmlForPath(GetRootDocument());
        }

        public IArchiveStorageStoredFileInfo GetFileInfoForPath(string relativePath)
        {
            var fullPath = FileUri(relativePath);
            var fi = new FileInfo(fullPath);
            return new ArchiveStorageStoredFileInfo(
                fi.LastWriteTime.ToUniversalTime(),
                fullPath,
                relativePath);
        }

        public Task<Stream> GetStreamForPathAsync(string relativePath)
        {
            var fs = new FileStream(FileUri(relativePath), FileMode.Open);
            return Task.FromResult<Stream>(fs);
        }
        
        public IAssetMetadata MakeAssetMetadata(XElement metsRoot, string admId)
        {
            // TODO - when we refactor the interface, move this out - it's not tied to the STORAGE impl any more.
            return new PremisMetadata(metsRoot, admId);
        }

        /// <summary>
        /// Only for born digital. The Archivematica METS keeps the name it has in the bag (METS.{guid}.xml)
        /// and lives in a directory named for the package, with slashes as underscores:
        /// PPHTH/B/2/89/8/11 is at PPHTH_B_2_89_8_11/METS.{guid}.xml
        /// </summary>
        public string GetRootDocument()
        {
            var packageDirectory = PackageIdentifier.Replace('/', '_');
            var metsFiles = Directory.GetFiles(FileUri(packageDirectory), "METS.*.xml");
            if (metsFiles.Length != 1)
            {
                throw new FileNotFoundException(
                    $"Expected one METS.*.xml in {packageDirectory}, found {metsFiles.Length}");
            }
            return $"{packageDirectory}/{Path.GetFileName(metsFiles[0])}";
        }
    }
}