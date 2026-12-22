using System.Text.Json.Nodes;

namespace CampusNetAuth;

/// <summary>state.json：跨进程共享的运行状态（userIndex、events、缓存、统计等）。</summary>
public static class State
{
    public static JsonObject Load()
    {
        try
        {
            return File.Exists(AppInfo.StatePath)
                ? Json.LoadObject(AppInfo.StatePath)
                : new JsonObject();
        }
        catch (Exception e)
        {
            Log.Warn("state.json 读取失败（按空状态处理）: {0}", e.Message);
            return new JsonObject();
        }
    }

    public static void Save(JsonObject state)
    {
        try
        {
            Json.SaveAtomic(AppInfo.StatePath, state);
        }
        catch (Exception e)
        {
            Log.Error("保存 state.json 失败: {0}", e.Message);
        }
    }

    /// <summary>合并式更新：保留其它字段（与 Python update_state 一致）。</summary>
    public static void Update(JsonObject patch, params string[] drop)
    {
        using var _ = new CrossProcessLock(AppInfo.StatePath + ".lock");
        var st = Load();
        foreach (var k in drop) st.Remove(k);
        foreach (var kv in patch) st[kv.Key] = kv.Value?.DeepClone();
        Save(st);
    }

    /// <summary>带锁的读-改-写。</summary>
    public static void Mutate(Action<JsonObject> mutate)
    {
        using var _ = new CrossProcessLock(AppInfo.StatePath + ".lock");
        var st = Load();
        mutate(st);
        Save(st);
    }

    public static string GetString(JsonObject st, string key, string def = "") =>
        st.GetString(key, def);
}

/// <summary>
/// 跨进程文件锁（O_CREAT|O_EXCL 语义）。超时/失败降级为"不加锁"，
/// 防止锁文件残留把写入永久卡死（与 Python 的 fail-open 一致）。
/// </summary>
public sealed class CrossProcessLock : IDisposable
{
    private FileStream? _fs;
    public bool Acquired => _fs != null;
    private readonly string _path;
    private readonly bool _deleteOnClose;

    public CrossProcessLock(string path, TimeSpan? timeout = null, bool deleteOnClose = false)
    {
        _path = path;
        _deleteOnClose = deleteOnClose;
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(3));
        while (true)
        {
            try
            {
                _fs = deleteOnClose
                    ? new FileStream(_path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)
                    : new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return;
            }
            catch (IOException)
            {
                if (DateTime.UtcNow >= deadline) return; // fail-open
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException) when (deleteOnClose)
            {
                // DeleteOnClose：上一个持有者刚释放时文件处于 delete-pending，紧接着的重试会短暂拿到
                // ACCESS_DENIED（不是权限问题）。按竞态重试，超时后仍按 fail-open 处理。
                if (DateTime.UtcNow >= deadline) return;
                Thread.Sleep(50);
            }
            catch
            {
                return; // 权限/路径异常：不加锁
            }
        }
    }

    public void Dispose()
    {
        if (_fs == null) return;
        try { _fs?.Dispose(); } catch { }
        _fs = null;
        if (_deleteOnClose) return;
        try { File.Delete(_path); } catch { }
    }
}
