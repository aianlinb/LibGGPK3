using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Eto.Drawing;
using Eto.Forms;

using LibBundledGGPK3;

using LibGGPK3;
using SystemExtensions;

namespace VPatchGGPK3;
public class MainWindow : Form {
	private readonly HttpClient http;

	private readonly RadioButton tw;
	private readonly TextBox ggpkPath;
	private readonly TextBox pin;
	private readonly TextArea output;
	private readonly LinkButton updateLink;

	public MainWindow() {
#if Mac
		static void closed(object? sender, EventArgs e) => Application.Instance.Quit();
		Closed += closed;
		Application.Instance.Terminating += (s, e) => Closed -= closed;
#endif
		var handler = new SocketsHttpHandler() { UseCookies = false };
		handler.SslOptions.CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
		handler.SslOptions.RemoteCertificateValidationCallback = delegate { return true; };
		http = new(handler) { DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher };

		var version = Assembly.GetExecutingAssembly().GetName().Version!;
		Title = $"VPatchGGPK3 (v{version.ToString(version.Revision == 0 ? 3 : 4)})";
		ClientSize = new(650, 400);
		MinimumSize = new(180, 355);

		var layout = new DynamicLayout();
		layout.BeginVertical(new Padding(5)).Spacing = new Size(5, 10);
		layout.AddRow(new Label() {
			Text = "Content.ggpk:",
			VerticalAlignment = VerticalAlignment.Center
		}, ggpkPath = new TextBox());
		layout.BeginHorizontal();
		layout.BeginVertical();
		layout.Add(new Button((_, _) => {
			using var ofd = new OpenFileDialog() {
				Title = "選擇 Content.ggpk/_.index.bin",
				Filters = {
					new("GGPK/Index File", ".ggpk", ".bin")
				}
			};
			if (File.Exists(ggpkPath.Text))
				ofd.FileName = ggpkPath.Text;
			if (ofd.ShowDialog(this) == DialogResult.Ok)
				ggpkPath.Text = ofd.FileName;
		}) { Text = "瀏覽", Height = 35 });
		layout.BeginCentered();
		layout.AddSeparateRow(new Padding(7, 0, 0, 0), controls: [
			tw = new RadioButton() {
				Text = "tw",
				Size = new Size(40, 30),
				Checked = true
			}, new RadioButton(tw) {
				Text = "cn",
				Size = new Size(40, 30)
			}
		]);
		layout.AddSeparateRow(new Padding(0, 5), controls: [
			new Label() {
				Text = "PIN: ",
				VerticalAlignment = VerticalAlignment.Center
			},
			pin = new TextBox() { Width = 50 }
		]);
		pin.KeyDown += (_, e) => {
			if (e.Key == Keys.Enter)
				OnButtonClick(pin, EventArgs.Empty);
		};
		layout.EndCentered();
		layout.Add(new Button(OnButtonClick) { Text = "套用中文化", Height = 35 });
		layout.AddSeparateRow(new Padding(0, 5), controls: [new Button(OnZipButtonClick) { Text = "套用 Zip", Height = 25 }]);
		layout.AddSeparateRow(new Padding(0, 10), controls: [new Button(OnRestoreClick) { Text = "還原所有修改", Height = 30 }]);
		layout.AddSpace();
		var link = new LinkButton() {
			Text = "poedb.tw",
			Height = 20
		};
		link.Click += (_, _) => Process.Start(new ProcessStartInfo("https://poedb.tw/chinese") { UseShellExecute = true });
		layout.AddCentered(link);
		layout.Add(new Button((_, _) => Close()) { Text = "關閉", Height = 35 });
		layout.EndBeginVertical();
		layout.Add(output = new TextArea() {
			ReadOnly = true
		}, null, true);
		layout.AddSeparateRow(new Padding(2, 4, 2, 1), controls: [updateLink = new LinkButton() {
			Size = new Size(-1, 16)
		}, new Label() {
			Text = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright,
			TextAlignment = TextAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center,
			Size = new Size(-1, 16)
		}]);
		updateLink.Click += (_, _) => Process.Start(new ProcessStartInfo("https://github.com/aianlinb/LibGGPK3/releases") { UseShellExecute = true });
		layout.EndVertical();
		layout.EndHorizontal();
		layout.EndVertical();
		LoadComplete += OnLoadComplete;
		Content = layout;

		Task.Run(async () => {
			try {
				var r = await http.GetStringAsync("https://raw.githubusercontent.com/aianlinb/LibGGPK3/main/.github/Version.txt");
				var array = r.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
				if (array.Length != 0 && Version.TryParse(array[0], out var latest) && version < latest)
					_ = Application.Instance.InvokeAsync(() => updateLink.Text = $"發現新版本(v{latest})！ 點擊前往下載");
				if (array.Length > 1 && Version.TryParse(array[1], out var minimum) && version < minimum) {
					_ = Application.Instance.InvokeAsync(() => {
						if (MessageBox.Show(this, "發現重大更新，請重新下載最新版本方可繼續使用！", MessageBoxButtons.OKCancel, MessageBoxType.Warning) == DialogResult.Ok)
							Process.Start(new ProcessStartInfo("https://github.com/aianlinb/LibGGPK3/releases") { UseShellExecute = true });
						Close();
						Application.Instance.Quit();
					});
				}
			} catch (Exception ex) {
				Debug.WriteLine(ex.GetNameAndMessage());
			}
		});

		void OnLoadComplete(object? sender, EventArgs e) {
			LoadComplete -= OnLoadComplete;
			var path = AppContext.BaseDirectory;
			if (string.IsNullOrEmpty(path))
				path = Path.GetDirectoryName(Environment.ProcessPath);
			if (!string.IsNullOrEmpty(path))
				Environment.CurrentDirectory = path;

			var args = Environment.GetCommandLineArgs();
			if (args.Length > 1 && TrySetPath(Path.GetFullPath(args[1])))
				return;

			var txt = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
				Environment.SpecialFolderOption.DoNotVerify) + "/LibGGPK3/VPatchGGPK3.txt";
			if (File.Exists(txt)) {
				try {
					if (TrySetPath(File.ReadAllText(txt)))
						return;
				} catch { /* No permission */ }
			}

			string x86;
			if (OperatingSystem.IsWindows() && (TrySetPath(
				(x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolderOption.DoNotVerify))
					+ @"\Grinding Gear Games\Path of Exile\Content.ggpk")
				|| TrySetPath(x86 + @"\Steam\steamapps\common\Path of Exile\Bundles2\_.index.bin")))
				return;
			string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
			if (OperatingSystem.IsMacOS() && (TrySetPath(home + "/Library/Application Support/Path of Exile/Content.ggpk")
				|| TrySetPath(home + "/Library/Application Support/Steam/steamapps/common/Path of Exile/Bundles2/_.index.bin")))
				return;
			if (OperatingSystem.IsLinux())
				TrySetPath(home + "/.steam/steam/steamapps/common/Path of Exile/Bundles2/_.index.bin");

			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			bool TrySetPath(string path) {
				if (File.Exists(path)) {
					ggpkPath.Text = path;
					return true;
				}
				return false;
			}
		}
	}

	private async void OnButtonClick(object? sender, EventArgs e) {
		Apply(true);
	}

	private async void OnZipButtonClick(object? sender, EventArgs e) {
		Apply(false);
	}

	private async Task<string?> VerifyPath() {
		var path = ggpkPath.Text;
		if (!File.Exists(path)) {
			MessageBox.Show(this, "檔案不存在! 請先選擇正確的ggpk/index路徑", "Error", MessageBoxType.Error);
			return null;
		}

		try {
			var dir = Directory.CreateDirectory(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
			Environment.SpecialFolderOption.DoNotVerify) + "/LibGGPK3").FullName;
			await File.WriteAllTextAsync(dir + "/VPatchGGPK3.txt", path);
		} catch { /*ignore*/ }

		return path;
	}

	private async Task<byte[]?> DownloadPatch(bool poe2) {
		output.Append("Getting patch information . . .\n", true);
		var baseUrl = poe2 ? "https://poe2db.tw/fg2/" : "https://poedb.tw/fg/";
		using var jd = await JsonDocument.ParseAsync(await http.GetStreamAsync(baseUrl + (tw.Checked ? "pin_tw.json" : "pin_cn.json")));
		var json = jd.RootElement;
		var url = await PatchClient.GetPatchCdnUrlAsync(PatchClient.ServerEndPoints.US);
		var officialVersion = url[(url.LastIndexOf('/', url.Length - 2) + 1)..^1];
		if (json.GetProperty("version").GetString()! != officialVersion) {
			MessageBox.Show(this, "Server Version not match Patch Version\n編年史中文化更新中，請稍後再嘗試", "Error", MessageBoxType.Error);
			output.Append("\nVersion not matched!\n", true);
			return null;
		}
		if (json.GetProperty("pin").GetString()! != pin.Text) {
			MessageBox.Show(this, $"無效的PIN碼\n請詳閱: https://poe{(poe2 ? "2" : "")}db.tw/chinese", "Error", MessageBoxType.Error);
			output.Append("\nPIN verification failed!\n", true);
			return null;
		}

		var md5 = json.GetProperty("md5").GetString()!;
		output.Append("Downloading patch file . . .\n", true);
		var b = await http.GetByteArrayAsync($"{baseUrl}{md5}.zip");
		if (!md5.Equals(Convert.ToHexString(System.Security.Cryptography.MD5.HashData(b)), StringComparison.OrdinalIgnoreCase)) {
			MessageBox.Show(this, "下載檔案的MD5校驗失敗，請檢查網路環境後再重試", "Error", MessageBoxType.Error);
			output.Append("\nMD5 verification failed!\n", true);
			return null;
		}
		return b;
	}

	private async void Apply(bool download) {
		var path = await VerifyPath();
		if (path is null)
			return;

		if (!download)
			MessageBox.Show(this, "使用zip方式中文化將不會驗證遊戲版本和檔案完整性!\n請確認已先將遊戲和zip更新到最新版本，否則將導致遊戲崩潰!",
				"Warning", MessageBoxButtons.OK, MessageBoxType.Warning);

		ZipArchive? zip = null;
		BundledGGPK? ggpk = null;
		LibBundle3.Index index = null!;
		try {
			output.Append($"Reading ggpk/index: {path}\n", true);
			if (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) {
				index = await Task.Run(() => new LibBundle3.Index(path, false));
			} else {
				var looseDirectory = OfficialLooseBundlePatch.GetLooseBundlesDirectory(path);
				ggpk = await Task.Run(() => new BundledGGPK(path, false, looseDirectory));
				index = ggpk.Index;
			}
			if (download) {
				string p;
				bool poe2 = ggpk is null
					? File.Exists(p = Path.GetFullPath($"{path}/../../gateway_list.txt"))
						&& File.ReadAllText(p, Encoding.Unicode).Contains("pathofexile2")
					: ggpk.Root["gateway_list.txt"] is LibGGPK3.Records.FileRecord fr
						&& Encoding.Unicode.GetString(fr.Read()).Contains("pathofexile2");
				if (await DownloadPatch(poe2) is not byte[] b)
					return;
				zip = new ZipArchive(new MemoryStream(b));
			} else {
				using var ofd = new OpenFileDialog() {
					Filters = { new("Zip File", ".zip") }
				};
				if (ofd.ShowDialog(this) != DialogResult.Ok)
					return;
				zip = ZipFile.OpenRead(ofd.FileName);
			}

			var total = zip.Entries.Count(e => !e.FullName.EndsWith('/'));
			output.Append($"Applying {total} files . . .\n", true);
			if (ggpk is not null) {
				total = await Task.Run(() => OfficialLooseBundlePatch.ApplyZip(ggpk, path, zip, p => Application.Instance.Invoke(() => output.Append($"Replaced: {p}\n"))));
			} else {
				total = await Task.Run(() => LibBundle3.Index.Replace(index!, zip.Entries, (fr, p) => {
					Application.Instance.Invoke(() => output.Append($"Replaced: {p}\n"));
					return false;
				}));
			}
				output.Append("\nAll finished\n", true);
			if (total <= 0)
				output.Append("Error: no files were replaced!\n", true);
			else
				output.Append("中文化完成!\n", true);
		} catch (Exception ex) {
			MessageBox.Show(this, ex.ToString(), "Error", MessageBoxType.Error);
			output.Append("Error!\n", true);
		} finally {
			zip?.Dispose();
			index?.Dispose();
			ggpk?.Dispose();
		}
	}

	private async void OnRestoreClick(object? sender, EventArgs e) {
		var path = await VerifyPath();
		if (path is null)
			return;

		if (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) {
			MessageBox.Show(this, "還原不支援Steam/Epic版本，請使用各平台驗證遊戲檔案的功能", "Error", MessageBoxButtons.OK, MessageBoxType.Error);
			return;
		}

		try {
			output.Append($"Restoring: {path}\n", true);
			await Task.Run(() => OfficialLooseBundlePatch.Restore(path));
			output.Append("Restored embedded index and removed loose bundle files.\n", true);
		} catch (FileNotFoundException ex) when (ex.FileName == OfficialLooseBundlePatchState.GetStatePath(path)) {
			MessageBox.Show(this, "沒有偵測到由本工具套用的中文化補丁，無需還原", "Info", MessageBoxButtons.OK, MessageBoxType.Information);
			return;
		} catch (OfficialLooseBundlePatchOutdatedException) {
			output.Append("偵測到內嵌索引已變更（遊戲可能已更新），無法安全還原。\n", true);
			if (MessageBox.Show(this,
				"自上次套用補丁後，遊戲的內嵌索引已經變更（遊戲可能已更新），無法安全還原。\r\n\r\n" +
				"如果您已確認遊戲已更新（或已驗證遊戲檔案），可以改為捨棄過期的補丁記錄：這只會刪除已套用的鬆散 bundle 檔案與記錄，絕不會寫回舊的索引。\r\n\r\n" +
				"是否要捨棄過期的補丁記錄？",
				"遊戲是否已更新？", MessageBoxButtons.YesNo, MessageBoxType.Warning) != DialogResult.Yes) {
				output.Append("已取消。\n\n", true);
				return;
			}
			try {
				OfficialLooseBundlePatch.DiscardState(path);
				output.Append("已捨棄過期的補丁記錄，目前的內嵌索引未被更動。\n", true);
			} catch (Exception ex2) {
				MessageBox.Show(this, "操作已停止，請保留補丁記錄和所有備份檔案。\r\n\r\n" + ex2, "Error", MessageBoxType.Error);
				output.Append("Error!\n", true);
				return;
			}
			output.Append($"Done!\n\n", true);
			output.ScrollToEnd();
			MessageBox.Show(this, "已捨棄過期的補丁記錄", "Done", MessageBoxButtons.OK, MessageBoxType.Information);
			Close();
			return;
		} catch (Exception ex) {
			MessageBox.Show(this, "還原已停止，請保留補丁記錄和所有備份檔案。\r\n\r\n" + ex, "Error", MessageBoxType.Error);
			output.Append("Error!\n", true);
			return;
		}
		output.Append($"Done!\n\n", true);
		output.ScrollToEnd();
		MessageBox.Show(this, "已還原所有修改", "Done", MessageBoxButtons.OK, MessageBoxType.Information);
		Close();
	}
}