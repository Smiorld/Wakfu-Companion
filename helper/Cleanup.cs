using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Forms;

internal static class Cleanup
{
    private const string Title = "沃土伴侣清理工具";
    private const string BrowserDataNote =
        "\n\n浏览器里的追踪器和设置可在浏览器中单独清除本地站点数据：\nhttp://127.0.0.1:18432/";

    [STAThread]
    public static void Main()
    {
        Application.EnableVisualStyles();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local) || !Path.IsPathRooted(local))
        {
            MessageBox.Show("无法确定当前用户的应用数据目录，未执行清理。", Title);
            return;
        }
        string netCache = Path.Combine(Path.GetTempPath(), ".net");
        string state = Path.Combine(local, "WakfuCompanion");
        string runtime = Path.Combine(netCache, "WakfuCompanion");
        var targets = new[] { state, runtime };

        using (var mutex = new Mutex(false, @"Local\WakfuCompanion"))
        {
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                MessageBox.Show("请先从 Windows 托盘退出沃土伴侣，再运行清理工具。", Title);
                return;
            }

            try
            {
                string confirmation = "将清理本体的网页缓存、更新包、日志目录偏好和临时运行库：\n\n" +
                    string.Join("\n", targets) + "\n\n游戏日志和便携程序文件会保留。" + BrowserDataNote;
                if (MessageBox.Show(confirmation, Title, MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

                var failures = new List<string>();
                foreach (string target in targets)
                {
                    try { DeleteTree(target); }
                    catch (IOException error)
                    {
                        failures.Add(target + "\n" + error.Message);
                    }
                    catch (UnauthorizedAccessException error)
                    {
                        failures.Add(target + "\n" + error.Message);
                    }
                }
                if (failures.Count > 0)
                    MessageBox.Show("部分文件未能清理：\n\n" + string.Join("\n\n", failures.ToArray()), Title);
                else
                    MessageBox.Show("本体缓存和本机设置已清理。" + BrowserDataNote, Title);
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    internal static void DeleteTree(string path)
    {
        if (HasReparseParent(path))
            throw new IOException("上级目录是重解析点，已跳过。");
        DeleteEntry(path);
    }

    private static bool HasReparseParent(string path)
    {
        for (var parent = Directory.GetParent(path); parent != null; parent = parent.Parent)
        {
            if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                return true;
        }
        return false;
    }

    private static void DeleteEntry(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            if ((attributes & FileAttributes.ReparsePoint) == 0)
                foreach (string entry in Directory.EnumerateFileSystemEntries(path))
                    DeleteEntry(entry);
            Directory.Delete(path, false);
        }
        else
        {
            if ((attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
    }
}
