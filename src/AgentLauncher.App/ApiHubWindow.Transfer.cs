using System.IO;
using System.Security.Cryptography;
using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;
using Microsoft.Win32;

namespace AgentLauncher.App;

internal sealed partial class ApiHubWindow
{
    private const string BundleScope = "配置包仅用于迁移元数据，不含 API 密钥、本机访问密钥、浏览器登录或 MCP 命令/环境。导入不会恢复登录；缺密钥的上游和直连客户端会跳过。本机客户端需要目标机器已有对应模型映射。提示词正文会随包导出，请先确认其中没有私人内容。";

    private Task ExportBundleAsync()
    {
        var picker = new SaveFileDialog
        {
            Title = "导出加密配置元数据", Filter = "API Hub 加密包 (*.hub.json)|*.hub.json", DefaultExt = ".hub.json",
            FileName = "api-hub-metadata.hub.json", AddExtension = true, OverwritePrompt = true
        };
        if (picker.ShowDialog(this) != true) return Task.CompletedTask;
        var form = new FormWindow(this, "导出配置元数据",
            [("password", "加密口令（至少 8 个字符）", "", false), ("repeat", "再次输入口令", "", false)],
            BundleScope + "\n保存到：" + picker.FileName, applyLabel: "加密并导出", secrets: ["password", "repeat"]);
        form.ApplyAsync = async draft =>
        {
            var password = draft.ReadValue("password");
            if (password != draft.ReadValue("repeat")) throw new InvalidDataException("两次输入的口令不一致。");
            var state = session.State.Copy();
            await Task.Run(() =>
            {
                var json = ApiHubBundleTransfer.ExportEncryptedBundle(state, password);
                var target = Path.GetFullPath(picker.FileName);
                var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(json);
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    { stream.Write(bytes); stream.Flush(true); }
                    File.Move(temporary, target, overwrite: true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            });
            status.Text = "已导出加密元数据包；密钥、浏览器登录和 MCP 配置未导出。";
            return true;
        };
        form.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task ImportBundleAsync()
    {
        var picker = new OpenFileDialog { Title = "导入配置元数据", Filter = "API Hub 加密包 (*.hub.json)|*.hub.json|JSON (*.json)|*.json", CheckFileExists = true, Multiselect = false };
        if (picker.ShowDialog(this) != true) return;
        var json = await Task.Run(() =>
        {
            using var stream = new FileStream(picker.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > ApiHubBundleTransfer.MaximumBundleBytes) throw new InvalidDataException("配置包超过 8 MiB 大小限制。");
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
            return reader.ReadToEnd();
        });
        ApiHubState? imported = null;
        var passwordForm = new FormWindow(this, "解密配置元数据", [("password", "配置包口令", "", false)],
            BundleScope + "\n来源：" + picker.FileName, applyLabel: "解密并预览", secrets: ["password"]);
        passwordForm.ApplyAsync = async draft =>
        {
            var password = draft.ReadValue("password");
            try { imported = await Task.Run(() => ApiHubBundleTransfer.ImportEncryptedBundle(json, password)); }
            catch (CryptographicException) { throw new InvalidDataException("口令不正确或配置包已被修改，请检查后重试。"); }
            return true;
        };
        if (passwordForm.ShowDialog() != true || imported is null) return;
        var metadata = imported;
        var summary = ApiHubBundleTransfer.MergeSafeMetadata(session.State.Copy(), metadata);
        var preview = new FormWindow(this, "确认导入元数据", [], BundleScope + "\n\n" + summary, applyLabel: "合并可用元数据");
        preview.ApplyAsync = async _ =>
        {
            string result = "";
            await session.SaveAsync(state => result = ApiHubBundleTransfer.MergeSafeMetadata(state, metadata));
            Render(); status.Text = result;
            return true;
        };
        preview.ShowDialog();
    }
}
