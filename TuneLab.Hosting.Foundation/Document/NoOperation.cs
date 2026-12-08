using System;

namespace TuneLab.Foundation;

// 不在任何撤销根下的对象开始操作时拿到的空句柄（见 IDataObject.BeginOperation）：没有文档可锁，Dispose 什么都不做。
public sealed class NoOperation : IDisposable
{
    public static readonly NoOperation Instance = new();

    NoOperation() { }

    public void Dispose() { }
}
