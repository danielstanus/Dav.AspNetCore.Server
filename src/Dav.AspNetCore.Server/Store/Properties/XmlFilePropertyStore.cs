using System.Xml;
using System.Xml.Linq;

namespace Dav.AspNetCore.Server.Store.Properties;

public class XmlFilePropertyStore : IPropertyStore
{
    private const string Namespace = "https://github.com/ThuCommix/Dav.AspNetCore.Server";
    private static readonly XName PropertyStore = XName.Get("PropertyStore", Namespace);
    private static readonly XName Property = XName.Get("Property", Namespace);

    // Concurrent requests on the same resource used to overwrite each other's file ("last write
    // wins", losing updates). A small set of striped locks serializes the read-modify-write cycle
    // per file without serializing unrelated resources (N-04). Stripes are process-lifetime and
    // bounded, so they are never removed.
    private static readonly SemaphoreSlim[] FileStripes =
        Enumerable.Range(0, 64).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();
    
    private readonly XmlFilePropertyStoreOptions options;
    private readonly Dictionary<IStoreItem, Dictionary<XName, PropertyData>> propertyCache = new();
    private readonly Dictionary<IStoreItem, bool> writeLookup = new();

    /// <summary>
    /// Initializes a new <see cref="XmlFilePropertyStore"/> class.
    /// </summary>
    /// <param name="options">The xml file property store options.</param>
    public XmlFilePropertyStore(XmlFilePropertyStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options, nameof(options));
        if (string.IsNullOrWhiteSpace(options.RootPath))
            throw new InvalidOperationException(
                "The xml file property store root path must be configured via XmlFilePropertyStoreOptions.RootPath.");
        this.options = options;
    }

    /// <summary>
    /// Commits the property store changes async.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns></returns>
    public async ValueTask SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        // Dirty entries are saved one file at a time so two concurrent requests cannot interleave
        // a read-modify-write cycle on the same file and lose each other's update.
        var dirtyEntries = propertyCache
            .Where(entry => writeLookup.ContainsKey(entry.Key))
            .Select(entry => (Item: entry.Key, Map: entry.Value,
                Path: StorePath.Resolve(options.RootPath, entry.Key.Uri.LocalPath + ".xml")))
            .OrderBy(entry => entry.Path, StringComparer.Ordinal)
            .ToList();

        foreach (var (item, map, xmlFilePath) in dirtyEntries)
        {
            using var _ = await AcquireStripesAsync(cancellationToken, xmlFilePath).ConfigureAwait(false);

            // Merge with the current file content: another request may have saved properties after
            // this instance loaded its cache. Dirty values win (a dirty null round-trips as an
            // empty element, exactly as before).
            var merged = await ReadFilePropertiesAsync(xmlFilePath, cancellationToken).ConfigureAwait(false);
            foreach (var propertyData in map)
                merged[propertyData.Key] = propertyData.Value;

            var propertyStore = new XElement(PropertyStore);
            var document = new XDocument(new XDeclaration("1.0", "utf-8", null),
                propertyStore);

            foreach (var propertyData in merged.Values)
            {
                propertyStore.Add(new XElement(Property, new XElement(propertyData.Name, propertyData.CurrentValue)));
            }

            var fileInfo = new FileInfo(xmlFilePath);
            if (fileInfo.Directory?.Exists == false)
                fileInfo.Directory.Create();

            // FileMode.Create truncates the file: File.OpenWrite keeps the trailing bytes of a
            // longer previous document, which leaves invalid XML behind after a shorter rewrite.
            await using var fileStream = new FileStream(xmlFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
            await document.SaveAsync(fileStream, SaveOptions.None, cancellationToken);

            propertyCache[item] = merged;
            writeLookup.Remove(item);
        }
    }

    /// <summary>
    /// Deletes all properties of the specified item async.
    /// </summary>
    /// <param name="item">The store item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns></returns>
    public async ValueTask DeletePropertiesAsync(
        IStoreItem item, 
        CancellationToken cancellationToken = default)
    {
        var xmlFilePath = StorePath.Resolve(options.RootPath, item.Uri.LocalPath + ".xml");
        using var _ = await AcquireStripesAsync(cancellationToken, xmlFilePath).ConfigureAwait(false);

        if (File.Exists(xmlFilePath))
            File.Delete(xmlFilePath);

        propertyCache.Remove(item);
    }

    /// <summary>
    /// Copies all properties of the specified item to the destination async.
    /// </summary>
    /// <param name="source">The source store item.</param>
    /// <param name="destination">The destination store item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns></returns>
    public async ValueTask CopyPropertiesAsync(
        IStoreItem source, 
        IStoreItem destination, 
        CancellationToken cancellationToken = default)
    {
        var sourceXmlFilePath = StorePath.Resolve(options.RootPath, source.Uri.LocalPath + ".xml");
        var destinationXmlFilePath = StorePath.Resolve(options.RootPath, destination.Uri.LocalPath + ".xml");

        using var _ = await AcquireStripesAsync(cancellationToken, sourceXmlFilePath, destinationXmlFilePath)
            .ConfigureAwait(false);
        
        if (File.Exists(sourceXmlFilePath))
        {
            var fileInfo = new FileInfo(destinationXmlFilePath);
            if (fileInfo.Directory?.Exists == false)
                fileInfo.Directory.Create();

            File.Copy(sourceXmlFilePath, destinationXmlFilePath, true);
        }

        if (propertyCache.TryGetValue(source, out var propertyMap))
        {
            propertyCache[destination] = propertyMap.ToDictionary(x => x.Key, x => x.Value);
        }
    }

    /// <summary>
    /// Sets a property of the specified item async.
    /// </summary>
    /// <param name="item">The store item.</param>
    /// <param name="propertyName">The property name.</param>
    /// <param name="propertyMetadata">The property metadata.</param>
    /// <param name="isRegistered">A value indicating whether the property is registered.</param>
    /// <param name="propertyValue">The property value.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns></returns>
    public async ValueTask<bool> SetPropertyAsync(
        IStoreItem item, 
        XName propertyName, 
        PropertyMetadata propertyMetadata,
        bool isRegistered,
        object? propertyValue,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item, nameof(item));
        ArgumentNullException.ThrowIfNull(propertyName, nameof(propertyName));
        
        if (!propertyCache.TryGetValue(item, out var propertyMap))
        {
            await GetPropertiesAsync(item, cancellationToken);
            propertyMap = propertyCache[item];
        }

        var propertyExists = propertyMap.ContainsKey(propertyName);
        if (propertyExists || options.AcceptCustomProperties || isRegistered)
        {
            propertyMap[propertyName] = new PropertyData(propertyName, propertyValue);
            writeLookup[item] = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets the properties of the specified item async.
    /// </summary>
    /// <param name="item">The store item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of stored properties.</returns>
    public async ValueTask<IReadOnlyCollection<PropertyData>> GetPropertiesAsync(
        IStoreItem item, 
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item, nameof(item));
        
        if (propertyCache.TryGetValue(item, out var propertyMap))
            return propertyMap.Values;
        
        var xmlFilePath = StorePath.Resolve(options.RootPath, item.Uri.LocalPath + ".xml");
        using var _ = await AcquireStripesAsync(cancellationToken, xmlFilePath).ConfigureAwait(false);

        // Re-check the cache: another request may have loaded the file while this one waited.
        if (propertyCache.TryGetValue(item, out propertyMap))
            return propertyMap.Values;

        var fileProperties = await ReadFilePropertiesAsync(xmlFilePath, cancellationToken).ConfigureAwait(false);

        propertyCache[item] = fileProperties;
        return fileProperties.Values;
    }

    /// <summary>
    /// Reads the property file without touching the cache. A missing or invalid file is treated
    /// as empty.
    /// </summary>
    private static async ValueTask<Dictionary<XName, PropertyData>> ReadFilePropertiesAsync(
        string xmlFilePath,
        CancellationToken cancellationToken)
    {
        var propertyDataList = new List<PropertyData>();

        if (!File.Exists(xmlFilePath))
            return new Dictionary<XName, PropertyData>();

        await using var fileStream = File.OpenRead(xmlFilePath);

        try
        {
            var document = await XDocument.LoadAsync(fileStream, LoadOptions.None, cancellationToken);
            var propertyStore = document.Element(PropertyStore);
            if (propertyStore == null)
                return new Dictionary<XName, PropertyData>();

            foreach (var propertyElement in propertyStore.Elements(Property))
            {
                // A property element without a value ("<name/>") is valid and must not break the
                // whole file; it round-trips as a property with a null value.
                var property = propertyElement.Elements().FirstOrDefault();
                if (property == null)
                    continue;

                object? propertyValue = null;
                if (property.FirstNode != null)
                {
                    propertyValue = property.FirstNode.NodeType switch
                    {
                        XmlNodeType.Text => property.Value,
                        XmlNodeType.Element => property.Elements().ToArray(),
                        _ => propertyValue
                    };
                }

                propertyDataList.Add(new PropertyData(property.Name, propertyValue));
            }
        }
        catch (XmlException)
        {
            // A file that is not valid XML (for example written by an older version that did not
            // truncate) is treated as empty, but the result is not cached so a later write cannot
            // silently persist the empty state over recoverable data.
            return new Dictionary<XName, PropertyData>();
        }

        var result = new Dictionary<XName, PropertyData>();
        foreach (var propertyData in propertyDataList)
            result[propertyData.Name] = propertyData;

        return result;
    }

    private static SemaphoreSlim StripeFor(string xmlFilePath)
        => FileStripes[(uint)(StringComparer.Ordinal.GetHashCode(xmlFilePath) & 0x7fffffff) % (uint)FileStripes.Length];

    /// <summary>
    /// Acquires the stripes guarding the given files, always in path order, so two concurrent
    /// operations on overlapping files cannot deadlock. The same file (or two files sharing a
    /// stripe) is only acquired once because <see cref="SemaphoreSlim"/> is not reentrant.
    /// </summary>
    private static async Task<IDisposable> AcquireStripesAsync(
        CancellationToken cancellationToken,
        params string[] xmlFilePaths)
    {
        var acquired = new List<SemaphoreSlim>();
        try
        {
            foreach (var path in xmlFilePaths.Distinct(StringComparer.Ordinal).OrderBy(static p => p, StringComparer.Ordinal))
            {
                var stripe = StripeFor(path);
                if (acquired.Contains(stripe))
                    continue;

                await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired.Add(stripe);
            }
        }
        catch
        {
            foreach (var stripe in acquired)
                stripe.Release();

            throw;
        }

        return new StripeScope(acquired);
    }

    private sealed class StripeScope(List<SemaphoreSlim> stripes) : IDisposable
    {
        public void Dispose()
        {
            foreach (var stripe in stripes)
                stripe.Release();
        }
    }
}