using System.Collections.Concurrent;

namespace WszSearcher.Core.FileNameSearch;

/// <summary>内存文件名索引——支持毫秒级前缀/包含/模糊搜索</summary>
public class FileNameIndex : IDisposable
{
    // 按全路径索引（权威表：去重、更新、删除的唯一事实来源）
    private readonly ConcurrentDictionary<string, FileRecord> _byPath = new(StringComparer.OrdinalIgnoreCase);
    // 追加式记录列表：更新/删除采用"墓碑"策略——旧记录留在 _allFiles 中但不再是 _byPath 的权威值，
    // 遍历时跳过；列表膨胀到阈值后在写锁内压缩（避免高频改名/覆盖写场景下的 O(n) List.Remove）
    private readonly List<FileRecord> _allFiles = [];
    private readonly ReaderWriterLockSlim _lock = new();

    private volatile bool _isReady;
    private volatile int _count; // volatile 确保跨线程可见性；语义为"活动记录数"（不含墓碑）

    /// <summary>索引是否就绪</summary>
    public bool IsReady => _isReady;
    /// <summary>索引文件总数（活动记录数，不含墓碑）</summary>
    public int Count => _count;

    /// <summary>统计在指定路径和扩展名范围内的文件数</summary>
    public int CountInPaths(IReadOnlyList<string> paths, IReadOnlyList<string>? extensions = null)
    {
        if (paths.Count == 0) return 0;
        _lock.EnterReadLock();
        try
        {
            var ps = paths.Select(p => p.EndsWith('\\') ? p : p + "\\").ToList();
            var exts = extensions is not null && extensions.Count > 0
                ? new HashSet<string>(extensions.Select(e => "." + e.TrimStart('.')), StringComparer.OrdinalIgnoreCase)
                : null;
            return CountCore(ps, exts);
        }
        finally { _lock.ExitReadLock(); }
    }

    private int CountCore(List<string> ps, HashSet<string>? exts)
    {
        var n = 0;
        foreach (var f in _allFiles)
        {
            if (!IsLive(f)) continue;
            if (!ps.Any(p => f.FullPath.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            if (exts is not null && !exts.Contains(Path.GetExtension(f.FullPath))) continue;
            n++;
        }
        return n;
    }

    /// <summary>记录是否仍为权威版本（未被更新替换或删除）。调用方需持有读锁或写锁。</summary>
    private bool IsLive(FileRecord record) =>
        _byPath.TryGetValue(record.FullPath, out var live) && ReferenceEquals(live, record);

    /// <summary>批量添加记录（首次建索引时使用）</summary>
    public void AddRange(IEnumerable<FileRecord> records)
    {
        _lock.EnterWriteLock();
        try
        {
            foreach (var record in records)
            {
                if (string.IsNullOrEmpty(record.FullPath)) continue;
                if (_byPath.TryRemove(record.FullPath, out _)) _count--; // 同路径重复：旧记录变墓碑
                _byPath[record.FullPath] = record;
                _allFiles.Add(record);
                _count++;
            }
            _isReady = true;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>添加或更新单条记录</summary>
    public void AddOrUpdate(FileRecord record)
    {
        if (string.IsNullOrEmpty(record.FullPath)) return;

        _lock.EnterWriteLock();
        try
        {
            if (_byPath.TryRemove(record.FullPath, out _))
            {
                // 更新：旧记录自动成为墓碑，无需从 _allFiles 中 O(n) 移除
                _byPath[record.FullPath] = record;
                _allFiles.Add(record);
            }
            else
            {
                _byPath[record.FullPath] = record;
                _allFiles.Add(record);
                _count++;
            }
            MaybeCompact();
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>删除记录</summary>
    public bool Remove(string fullPath)
    {
        _lock.EnterWriteLock();
        try
        {
            if (_byPath.TryRemove(fullPath, out _))
            {
                // 墓碑化：_allFiles 中的旧记录在遍历时被 IsLive 过滤掉
                _count--;
                return true;
            }
            return false;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>墓碑占比过高时压缩 _allFiles（写锁内重建）。阈值：容量超过活动数 2 倍且至少多出 5 万条。</summary>
    private void MaybeCompact()
    {
        if (_allFiles.Count < _count * 2 + 50_000) return;
        var live = _byPath.Values.ToList();
        _allFiles.Clear();
        _allFiles.AddRange(live);
    }

    /// <summary>搜索文件名（仅在指定路径范围内）</summary>
    public List<FileRecord> Search(string query, IReadOnlyList<string> paths, int maxResults = 50)
    {
        if (string.IsNullOrWhiteSpace(query) || !_isReady)
            return [];

        var q = query.Trim();
        var phaseMax = Math.Max(1, maxResults / 3); // 前 3 阶段只占 1/3，给拼音留 2/3
        var ascii = IsAscii(q);
        var ps = paths.Count > 0
            ? paths.Select(p => p.EndsWith('\\') ? p : p + "\\").ToList()
            : null;

        // 按匹配阶段分桶收集：锁内单次遍历、边匹配边早停，不再复制全表快照
        var b1 = new List<FileRecord>(); // 前缀匹配
        var b2 = new List<FileRecord>(); // 文件名包含
        var b3 = new List<FileRecord>(); // 路径包含
        var b4 = new List<FileRecord>(); // 拼音
        var total3 = 0;                  // b1+b2+b3 合计（对应旧实现的 phaseMax 预算）

        _lock.EnterReadLock();
        try
        {
            foreach (var record in _allFiles)
            {
                if (!IsLive(record)) continue;
                if (ps is not null && !ps.Any(p => record.FullPath.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (total3 < phaseMax)
                {
                    if (record.FileName.StartsWith(q, StringComparison.OrdinalIgnoreCase)) { b1.Add(record); total3++; }
                    else if (record.FileName.Contains(q, StringComparison.OrdinalIgnoreCase)) { b2.Add(record); total3++; }
                    else if (record.FullPath.Contains(q, StringComparison.OrdinalIgnoreCase)) { b3.Add(record); total3++; }
                    else if (ascii && IsPinyinMatch(record, q)) { b4.Add(record); }
                }
                else if (ascii && total3 + b4.Count < maxResults && IsPinyinMatch(record, q))
                {
                    b4.Add(record);
                }

                // 全部桶都满则提前结束
                if (total3 >= phaseMax && total3 + b4.Count >= maxResults) break;
            }
        }
        finally { _lock.ExitReadLock(); }

        var results = new List<FileRecord>(b1.Count + b2.Count + b3.Count + b4.Count);
        results.AddRange(b1);
        results.AddRange(b2);
        results.AddRange(b3);
        results.AddRange(b4);
        return results;
    }

    /// <summary>搜索文件名（全盘，向后兼容）</summary>
    public List<FileRecord> Search(string query, int maxResults = 50)
    {
        return Search(query, Array.Empty<string>(), maxResults);
    }

    private static bool IsPinyinMatch(FileRecord record, string q) =>
        (record.NamePinyin.Length > 0 && record.NamePinyin.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
        (record.NameFullPinyin.Length > 0 && record.NameFullPinyin.Contains(q, StringComparison.OrdinalIgnoreCase));

    private static bool IsAscii(string s)
    {
        foreach (var c in s) if (c > 127) return false;
        return true;
    }

    /// <summary>清空索引</summary>
    public void Clear()
    {
        _lock.EnterWriteLock();
        try
        {
            _byPath.Clear();
            _allFiles.Clear();
            _count = 0;
            _isReady = false;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void Dispose()
    {
        _lock.Dispose();
    }
}
