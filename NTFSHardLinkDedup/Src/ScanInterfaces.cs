using System.Collections.Generic;

namespace NTFSHardLinkDedup.Src
{
    /// <summary>
    /// 两种扫描模式共用的结果条目。路径为相对扫描根的路径。
    /// </summary>
    public readonly record struct ScanEntry(string Path, bool IsDirectory);

    /// <summary>
    /// 两种扫描模式共用的只读结果视图。
    /// </summary>
    public interface IScanResult
    {
        long Count { get; }
        IEnumerable<ScanEntry> EnumerateEntries();
    }
}
