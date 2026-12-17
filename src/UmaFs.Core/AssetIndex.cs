using System.Collections.Concurrent;
using UmamusumeData;

namespace UmaFs.Core;

/// <summary>把 meta 清单组织成目录树，供 CLI 与虚拟盘共享。</summary>
public sealed class AssetIndex
{
    private readonly ConcurrentDictionary<string, bool> _existsCache = new(StringComparer.OrdinalIgnoreCase);

    public DirNode Root { get; }
    public string PersistentRoot { get; }
    public IReadOnlyList<ManifestEntry> Entries { get; }
    public int ManifestCount { get; }

    /// <summary>是否来自 CDN 目录布局（而非本机 meta）。</summary>
    public bool IsCdn { get; private set; }
    /// <summary>CDN 根目录。</summary>
    public string? CdnRoot { get; private set; }
    /// <summary>全部文件节点（CDN 模式下 find/stats 依赖它）。</summary>
    public IReadOnlyList<FileNode> AllFiles => _allFiles;
    private readonly List<FileNode> _allFiles = new();
    public string MasterMdbPath => Path.Combine(PersistentRoot, "master", "master.mdb");

    /// <summary>数据文件是否真的在磁盘上（带缓存，避免枚举目录时反复 stat）。</summary>
    public bool FileExists(FileNode node)
    {
        if (node.IsRealFile) return File.Exists(node.BlobPath);
        return _existsCache.GetOrAdd(node.BlobPath, static p => File.Exists(p));
    }

    private AssetIndex(string persistentRoot, List<ManifestEntry> entries)
    {
        PersistentRoot = persistentRoot;
        Entries = entries;
        Root = new DirNode("\\", parent: null);

        int manifests = 0;
        foreach (var e in entries)
        {
            string name = e.Name.Replace('\\', '/');
            string blob = Path.Combine(persistentRoot, "dat", e.HashName[..2], e.HashName);

            if (name.StartsWith('/'))
            {
                // 顶层清单（//root, //Windows, //chara …）归到 _manifests
                string fileName = name.TrimStart('/');
                if (fileName.Length == 0) continue;
                AddFile(EnsureDirectory("_manifests"), new FileNode(fileName, e, blob));
                manifests++;
                continue;
            }

            var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            DirNode cur = Root;
            for (int i = 0; i < parts.Length - 1; i++) cur = EnsureDirectory(cur, parts[i]);
            AddFile(cur, new FileNode(parts[^1], e, blob));
        }
        ManifestCount = manifests;

        // 明文 SQLite 库，旁挂出来方便直接用工具打开
        string master = Path.Combine(persistentRoot, "master", "master.mdb");
        if (File.Exists(master)) AddFile(EnsureDirectory("_master"), new FileNode("master.mdb", master));
    }

    /// <summary>
    /// 从 CDN 目录布局构建索引：清单取自 &lt;cdnRoot&gt;/Manifest，
    /// 数据取自 &lt;cdnRoot&gt;/{Windows|Android|IOS}/assetbundles 与 &lt;cdnRoot&gt;/Generic。
    /// 这样即使本机游戏数据不全，也能把服务器上那份挂出来取回。
    /// </summary>
    public static AssetIndex FromCdn(string cdnRoot, GamePlatform platform, Action<string>? log = null)
    {
        string manifestDir = Path.Combine(cdnRoot, "Manifest");
        if (!Directory.Exists(manifestDir))
            throw new DirectoryNotFoundException($"CDN 清单目录不存在: {manifestDir}");

        // 载入并解析全部清单
        var raw = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var parsed = new Dictionary<string, List<RemoteAsset>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(manifestDir, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(f);
            byte[] bytes;
            try { bytes = File.ReadAllBytes(f); } catch { continue; }
            if (bytes.Length < 7 || bytes[0] != 0x04 || bytes[1] != 0x22) continue; // LZ4 frame
            try
            {
                parsed[name] = RemoteManifest.ParseManifestBytes(bytes);
                raw[name] = bytes;
            }
            catch { }
        }
        log?.Invoke($"CDN 清单: {parsed.Count} 个");

        // root 清单 = 名字恰好是三个平台的那份
        var rootKv = parsed.FirstOrDefault(kv =>
            kv.Value.Count == 3 &&
            kv.Value.All(a => a.Name is "Windows" or "Android" or "IOS" or "iOS"));
        if (rootKv.Value is null)
            throw new InvalidOperationException("CDN 目录里找不到 root 清单（3 行：Windows/Android/iOS）");

        var platRow = rootKv.Value.FirstOrDefault(a =>
            a.Name.Equals(platform.ManifestName(), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"root 清单里没有 {platform.ManifestName()}");
        log?.Invoke($"平台: {platform.ManifestName()}  平台清单 {platRow.Hash}");

        if (!parsed.TryGetValue(platRow.Hash, out var platRows))
            throw new InvalidOperationException($"缺少 {platform.ManifestName()} 平台清单文件: {platRow.Hash}");

        var index = new AssetIndex(cdnRoot, new List<ManifestEntry>())
        {
            IsCdn = true,
            CdnRoot = cdnRoot
        };

        int sub = 0, missing = 0;
        foreach (var m in platRows)
        {
            if (m.Name.Equals(platform.ManifestName(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!parsed.TryGetValue(m.Hash, out var rows)) { missing++; continue; }
            sub++;

            foreach (var a in rows)
            {
                string name = a.Name.Replace('\\', '/');
                string blob = Path.HasExtension(a.Name)
                    ? Path.Combine(cdnRoot, "Generic", a.Hash[..2], a.Hash)
                    : Path.Combine(cdnRoot, platform.AssetFolder(), "assetbundles", a.Hash[..2], a.Hash);

                var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                DirNode cur = index.Root;
                for (int i = 0; i < parts.Length - 1; i++) cur = EnsureDirectory(cur, parts[i]);
                index.AddFile(cur, new FileNode(parts[^1], a.Size, a.Key, a.Hash, a.Group, "", blob)
                {
                    SuggestedExtension = Path.HasExtension(a.Name) ? "" : ".unity3d"
                });
            }
        }

        // 清单本身也挂出来，方便直接取
        var mdir = EnsureDirectory(index.Root, "_manifests");
        foreach (var kv in raw)
            index.AddFile(mdir, new FileNode(kv.Key, kv.Value.Length, 0, kv.Key, 0, "", Path.Combine(manifestDir, kv.Key))
            {
                SuggestedExtension = ".manifest"
            });

        log?.Invoke($"分清单: {sub} 个（缺 {missing}），条目 {index._allFiles.Count}");
        return index;
    }

    public static AssetIndex Load(string persistentRoot)
    {
        UmaDataHelper.UmamusumeDirectory = persistentRoot;
        UmaDataHelper.Initialize();
        var entries = UmaDataHelper.GetManifestEntries();
        return new AssetIndex(persistentRoot, entries);
    }

    private DirNode EnsureDirectory(string name) => EnsureDirectory(Root, name);

    private static DirNode EnsureDirectory(DirNode parent, string name)
    {
        if (parent.Children.TryGetValue(name, out var existing) && existing is DirNode d) return d;
        var dir = new DirNode(name, parent);
        parent.Children[name] = dir;
        parent.Invalidate();
        return dir;
    }

    private void AddFile(DirNode parent, FileNode file)
    {
        file.Parent = parent;
        if (parent.Children.TryGetValue(file.Name, out var existing))
        {
            // 同名文件/目录冲突：保留目录，文件退让加后缀
            if (existing is DirNode) file.Name = file.Name + "~file";
            else return;
        }
        parent.Children[file.Name] = file;
        parent.Invalidate();
        _allFiles.Add(file);
    }

    /// <summary>
    /// 解析 \a\b\c 形式的路径（大小写不敏感）。允许用户带上自动补的扩展名，
    /// 例如 chara\chr1001\chr_icon_1001.unity3d 也能解析到清单里的 chr_icon_1001。
    /// </summary>
    public FsNode? Resolve(string path)
    {
        var parts = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        FsNode cur = Root;
        foreach (var part in parts)
        {
            if (cur is not DirNode dir) return null;
            if (dir.Children.TryGetValue(part, out var next))
            {
                cur = next;
                continue;
            }
            int dot = part.LastIndexOf('.');
            if (dot > 0 && dir.Children.TryGetValue(part[..dot], out var stripped))
            {
                cur = stripped;
                continue;
            }
            return null;
        }
        return cur;
    }

    public IEnumerable<FileNode> EnumerateFiles(FsNode node, bool recursive)
    {
        switch (node)
        {
            case FileNode f:
                yield return f;
                break;
            case DirNode d:
                foreach (var child in d.GetChildren())
                {
                    if (child is FileNode cf) yield return cf;
                    else if (recursive)
                        foreach (var nf in EnumerateFiles(child, true)) yield return nf;
                }
                break;
        }
    }
}

public abstract class FsNode
{
    protected FsNode(string name, DirNode? parent)
    {
        Name = name;
        Parent = parent;
    }

    /// <summary>清单里的原始名称（挂载时去掉扩展名后能还原成它）。</summary>
    public string Name { get; set; }

    public DirNode? Parent { get; internal set; }

    /// <summary>展示名：文件会按类型补扩展名（.unity3d / .awb / .usm …）。</summary>
    public virtual string DisplayName => Name;

    /// <summary>带扩展名的完整路径（导出、显示用）。</summary>
    public string DisplayPath
    {
        get
        {
            if (Parent is null) return "\\";
            var stack = new Stack<string>();
            stack.Push(DisplayName);
            FsNode? n = Parent;
            while (n is not null && n.Parent is not null)
            {
                stack.Push(n.Name);
                n = n.Parent;
            }
            return "\\" + string.Join("\\", stack);
        }
    }

    public string FullPath
    {
        get
        {
            if (Parent is null) return "\\";
            var stack = new Stack<string>();
            FsNode? n = this;
            while (n is not null && n.Parent is not null)
            {
                stack.Push(n.Name);
                n = n.Parent;
            }
            return "\\" + string.Join("\\", stack);
        }
    }

    public abstract bool IsDirectory { get; }
}

public sealed class DirNode : FsNode
{
    private volatile FsNode[]? _ordered;

    public DirNode(string name, DirNode? parent) : base(name, parent) { }

    public Dictionary<string, FsNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

    public override bool IsDirectory => true;

    internal void Invalidate() => _ordered = null;

    /// <summary>目录项缓存：目录在前、按名称排序，枚举大目录时不必每次重排。</summary>
    public FsNode[] GetChildren()
    {
        var cached = _ordered;
        if (cached is not null) return cached;
        lock (Children)
        {
            cached = _ordered;
            if (cached is not null) return cached;
            var list = Children.Values.ToArray();
            Array.Sort(list, static (a, b) =>
            {
                if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            _ordered = cached = list;
            return cached;
        }
    }
}

public sealed class FileNode : FsNode
{
    private string? _display;

    public FileNode(string name, ManifestEntry entry, string blobPath) : base(name, null)
    {
        Entry = entry;
        IsRealFile = false;
        BlobPath = blobPath;
        LearnedSize = entry.Length;
        LearnedKey = (ulong)entry.EncryptionKey;
        LearnedHash = entry.HashName;
        LearnedGroup = (int)entry.Group;
        LearnedDeps = entry.Dependencies;
    }

    /// <summary>来自 CDN 清单（BSV）的节点：名称/大小/密钥/hash 直接来自清单行。</summary>
    public FileNode(string name, long size, ulong key, string hash, int group, string deps, string blobPath)
        : base(name, null)
    {
        Entry = null;
        IsRealFile = false;
        BlobPath = blobPath;
        LearnedSize = size;
        LearnedKey = key;
        LearnedHash = hash;
        LearnedGroup = group;
        LearnedDeps = deps;
    }

    /// <summary>旁挂的真实文件（如 master.mdb），直接透传，不经过解密。</summary>
    public FileNode(string name, string realPath) : base(name, null)
    {
        Entry = null;
        IsRealFile = true;
        BlobPath = realPath;
    }

    public ManifestEntry? Entry { get; }
    public bool IsRealFile { get; }
    public string BlobPath { get; }

    /// <summary>CDN 节点没有 ManifestEntry 时的建议扩展名（如 .unity3d）。</summary>
    public string SuggestedExtension { get; init; } = "";

    public long LearnedSize { get; }
    public ulong LearnedKey { get; }
    public string LearnedHash { get; } = "";
    public int LearnedGroup { get; }
    public string LearnedDeps { get; } = "";

    public override bool IsDirectory => false;

    public override string DisplayName => _display ??= Naming.WithExtension(this);

    /// <summary>解密后的大小（取自清单，不访问磁盘）。</summary>
    public long Size => IsRealFile ? new FileInfo(BlobPath).Length : LearnedSize;

    public ulong Key => LearnedKey;
    public string Hash => LearnedHash;
    public int Group => LearnedGroup;
    public string Dependencies => LearnedDeps;

    public bool Encrypted => LearnedKey != 0;
}
