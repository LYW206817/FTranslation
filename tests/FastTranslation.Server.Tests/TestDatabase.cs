using FastTranslation.Server.Storage;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Tests;

/// <summary>只释放当前用例的 SQLite 连接和临时文件，允许其他测试宿主继续并行请求。</summary>
internal static class TestDatabase
{
    internal static void ClearPool(ServerDatabase database)
    {
        // v248：清空全进程的池会让另一个宿主在开通套餐时拿到已释放的连接并返回 500。
        // 复用真实连接串定位当前库的池，避免复制连接选项后与服务端漂移。
        using var connection = database.Open();
        SqliteConnection.ClearPool(connection);
    }

    internal static void Cleanup(string path)
    {
        // 未启动过的宿主没有库文件，不要为了回收临时库反而建一个新库。
        if (!File.Exists(path)) return;
        ClearPool(new ServerDatabase(path));
        TryDeleteFile(path);
        TryDeleteFile(path + "-wal");
        TryDeleteFile(path + "-shm");
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Windows 偶尔还持有句柄；只留下本测试的临时文件，不覆盖原始断言结果。
        }
    }
}
