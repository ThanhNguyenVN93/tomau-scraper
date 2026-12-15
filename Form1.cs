using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Drawing.Printing;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ToMauScraper
{
    public partial class Form1 : Form
    {
        private const string AppVersion = "1.0.9";
        private const string GithubRepo = "ThanhNguyenVN93/tomau-scraper";

        private static readonly HttpClient _http = new HttpClient();
        private static readonly Font CardNameFont = new Font("Segoe UI", 7.5f);
        private static readonly Font CardButtonFont = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        private const int PageSize = 60;
        private List<TrainhItem> _allSearchItems = new List<TrainhItem>();
        private List<TrainhItem> _filteredItems = new List<TrainhItem>();
        private List<TrainhItem> _currentItems = new List<TrainhItem>();
        private int _displayLimit = PageSize;
        private bool _suppressCategoryFilter;
        private AppSettings _settings;
        private List<CachedItem> _favorites = new List<CachedItem>();
        private HashSet<string> _favoriteUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private AutoCompleteStringCollection _recentSearchSource;
        private CancellationTokenSource _searchCts;
        private CancellationTokenSource _thumbCts;
        private CancellationTokenSource _downloadCts;
        private string _lastSavedPath;

        static Form1()
        {
            SetupHttp();
        }

        // ── Controls ──────────────────────────────────────────────────────────
        private TextBox txtSearch;
        private Button btnSearch;
        private Button btnRefresh;
        private Button btnDownloadAll;
        private Button btnFavorites;
        private Button btnCancel;
        private ProgressBar progressBar;
        private Label lblStatus;
        private LinkLabel lnkOpenFolder;
        private LinkLabel lnkCachedOffline;
        private LinkLabel lnkClearCache;
        private FlowLayoutPanel flowPanel;
        private Panel topPanel;
        private Panel filterPanel;
        private ComboBox cmbCategory;
        private Label lblFilterCount;
        private Button btnLoadMore;
        private CheckBox chkSelectAll;
        private ComboBox cmbPrintLayout;
        private Button btnPrintSelected;
        private bool _suppressSelectAll;

        public Form1()
        {
            InitializeComponent();
            _settings = LoadSettings();
            _favorites = LoadFavorites();
            _favoriteUrls = new HashSet<string>(_favorites.Select(f => f.PageUrl).Where(u => !string.IsNullOrEmpty(u)), StringComparer.OrdinalIgnoreCase);
            BuildUI();
            this.FormClosing += (s, e) => SaveWindowState();
            // Không set AcceptButton — tránh Form nuốt Enter trước IME
            this.KeyPreview = false;
            _ = RunStartupChecksAsync();
        }

        private async Task RunStartupChecksAsync()
        {
            // Check cập nhật TRƯỚC — nếu chọn "Tự động", app sẽ tự thoát để áp dụng
            // bản mới, không cần đi tiếp các bước sau (kết nối tomau.vn...).
            await CheckForUpdatesAsync();
            await CheckConnectivityOnStartupAsync();
        }

        // ─── Kiểm tra kết nối khi mở form ───────────────────────────────────────
        private async Task CheckConnectivityOnStartupAsync()
        {
            SetStatus("Đang kiểm tra kết nối tới tomau.vn...", true);
            var cts = new CancellationTokenSource();
            var checkTask = _http.GetAsync("https://tomau.vn/", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            bool ownershipTransferred = false;

            try
            {
                var timeoutTask = Task.Delay(TimeSpan.FromSeconds(8));
                if (await Task.WhenAny(checkTask, timeoutTask) == timeoutTask)
                {
                    var choice = MessageBox.Show(
                        "Kết nối tới tomau.vn đang mất nhiều thời gian hơn bình thường.\n\n" +
                        "Bấm \"Yes\" để tiếp tục đợi, \"No\" để hủy (bạn vẫn có thể tìm kiếm bình thường sau).",
                        "Kết nối chậm", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

                    if (choice == DialogResult.No)
                    {
                        cts.Cancel();
                        SetStatus("Đã hủy kiểm tra kết nối.", false);
                        ownershipTransferred = true;
                        _ = checkTask.ContinueWith(t =>
                        {
                            var _ = t.Exception;
                            if (t.Status == TaskStatus.RanToCompletion) t.Result?.Dispose();
                            cts.Dispose();
                        }, TaskScheduler.Default);
                        return;
                    }
                }

                using var response = await checkTask;
                SetStatus(response.IsSuccessStatusCode
                    ? "✔ Kết nối tomau.vn ổn định."
                    : $"⚠ tomau.vn phản hồi bất thường (HTTP {(int)response.StatusCode}).", false);
            }
            catch (OperationCanceledException)
            {
                SetStatus("Đã hủy kiểm tra kết nối.", false);
            }
            catch (Exception ex)
            {
                SetStatus(DescribeNetworkError(ex), false);
            }
            finally
            {
                if (!ownershipTransferred) cts.Dispose();
            }
        }

        // ─── Kiểm tra bản cập nhật (chỉ báo + link, không tự tải/cài) ──────────
        // manual=true (người dùng tự bấm) sẽ luôn phản hồi rõ ràng (kể cả khi đã mới
        // nhất hoặc lỗi mạng); manual=false (tự động lúc mở app) im lặng nếu lỗi.
        private class UpdateInfo
        {
            public string Version;
            public string ReleaseUrl;
            public string ZipAssetUrl;
        }

        [DataContract]
        private class GithubReleaseDto
        {
            [DataMember(Name = "tag_name")] public string TagName { get; set; }
            [DataMember(Name = "html_url")] public string HtmlUrl { get; set; }
            [DataMember(Name = "assets")] public List<GithubAssetDto> Assets { get; set; }
        }

        [DataContract]
        private class GithubAssetDto
        {
            [DataMember(Name = "browser_download_url")] public string BrowserDownloadUrl { get; set; }
        }

        private async Task<UpdateInfo> GetLatestReleaseInfoAsync()
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{GithubRepo}/releases/latest");
            req.Headers.Add("Accept", "application/vnd.github+json");
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;

            using var stream = await resp.Content.ReadAsStreamAsync();
            var serializer = new DataContractJsonSerializer(typeof(GithubReleaseDto));
            var dto = serializer.ReadObject(stream) as GithubReleaseDto;
            if (dto == null || string.IsNullOrWhiteSpace(dto.TagName)) return null;

            string versionStr = dto.TagName.Trim().TrimStart('v', 'V');
            if (!Version.TryParse(versionStr, out _)) return null;

            string fallbackUrl = $"https://github.com/{GithubRepo}/releases/latest";
            string releaseUrl = IsAllowedGithubUrl(dto.HtmlUrl) ? dto.HtmlUrl : fallbackUrl;
            string zipUrl = dto.Assets?
                .Select(a => a?.BrowserDownloadUrl)
                .FirstOrDefault(u => !string.IsNullOrEmpty(u)
                    && u.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && IsAllowedGithubUrl(u));

            return new UpdateInfo
            {
                Version = versionStr,
                ReleaseUrl = releaseUrl,
                ZipAssetUrl = zipUrl
            };
        }

        // ─── Kiểm tra bản cập nhật ───────────────────────────────────────────────
        // manual=true (người dùng tự bấm link) sẽ luôn phản hồi rõ ràng (kể cả khi
        // đã mới nhất hoặc lỗi mạng); manual=false (tự động lúc mở app) im lặng nếu lỗi.
        private async Task CheckForUpdatesAsync(bool manual = false)
        {
            UpdateInfo info;
            try
            {
                info = await GetLatestReleaseInfoAsync();
            }
            catch
            {
                if (manual) MessageBox.Show("Không kiểm tra được bản cập nhật — kiểm tra kết nối mạng.",
                    "Kiểm tra cập nhật", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (info == null)
            {
                if (manual) MessageBox.Show("Không kiểm tra được bản cập nhật (không kết nối được GitHub).",
                    "Kiểm tra cập nhật", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!Version.TryParse(info.Version, out var latestVer) ||
                !Version.TryParse(AppVersion, out var currentVer) ||
                latestVer <= currentVer)
            {
                if (manual) MessageBox.Show($"Bạn đang dùng phiên bản mới nhất (v{AppVersion}).",
                    "Kiểm tra cập nhật", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string choice = ShowUpdateDialog(info);
            if (choice == "auto")
                await PerformAutoUpdateAsync(info);
            else if (choice == "manual")
                OpenExternalUrl(info.ReleaseUrl);
            // "skip": không làm gì, tiếp tục dùng bản hiện tại
        }

        // ─── Dialog chọn cách cập nhật: Tự động / Thủ công kèm link ────────────
        private string ShowUpdateDialog(UpdateInfo info)
        {
            using var dlg = new Form
            {
                Text = "Có bản cập nhật mới",
                Size = new Size(480, 260),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false,
                MinimizeBox = false,
                Icon = this.Icon
            };

            var lbl = new Label
            {
                Text = $"Đã có phiên bản mới v{info.Version} (đang dùng v{AppVersion}).\nChọn cách cập nhật:",
                Location = new Point(15, 15),
                Size = new Size(440, 40)
            };

            var rbAuto = new RadioButton
            {
                Text = "Tự động cập nhật ngay (tải và áp dụng luôn)",
                Location = new Point(20, 65),
                AutoSize = true,
                Checked = true
            };
            var rbManual = new RadioButton
            {
                Text = "Thủ công — tôi tự mở link tải",
                Location = new Point(20, 92),
                AutoSize = true
            };

            var txtLink = new TextBox
            {
                Text = info.ReleaseUrl,
                Location = new Point(20, 125),
                Width = 430,
                Enabled = false
            };

            var btnOk = new Button
            {
                Text = "Tiếp tục",
                Location = new Point(260, 175),
                Size = new Size(90, 32),
                DialogResult = DialogResult.OK,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(41, 182, 246),
                ForeColor = Color.White
            };
            var btnSkip = new Button
            {
                Text = "Bỏ qua",
                Location = new Point(360, 175),
                Size = new Size(90, 32),
                DialogResult = DialogResult.Cancel,
                FlatStyle = FlatStyle.Flat
            };

            dlg.Controls.AddRange(new Control[] { lbl, rbAuto, rbManual, txtLink, btnOk, btnSkip });
            dlg.AcceptButton = btnOk;
            dlg.CancelButton = btnSkip;

            var result = dlg.ShowDialog(this);
            if (result != DialogResult.OK) return "skip";
            return rbAuto.Checked ? "auto" : "manual";
        }

        // ─── Tự động tải + áp dụng bản cập nhật ─────────────────────────────────
        // Tải file zip release, giải nén, rồi dùng 1 batch script chờ app đóng hẳn
        // mới ghi đè exe (vì exe đang chạy không thể tự ghi đè chính nó) và khởi
        // động lại. App tự thoát ngay sau khi script được khởi chạy.
        private async Task PerformAutoUpdateAsync(UpdateInfo info)
        {
            if (string.IsNullOrEmpty(info.ZipAssetUrl) || !IsAllowedGithubUrl(info.ZipAssetUrl))
            {
                MessageBox.Show("Không tìm thấy file cập nhật để tải tự động — vui lòng tải thủ công.",
                    "Cập nhật thất bại", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                OpenExternalUrl(info.ReleaseUrl);
                return;
            }

            SetStatus($"Đang tải bản cập nhật v{info.Version}...", true);
            try
            {
                var bytes = await _http.GetByteArrayAsync(info.ZipAssetUrl);

                string tempDir = Path.Combine(Path.GetTempPath(), "ToMauScraper_update_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                string zipPath = Path.Combine(tempDir, "update.zip");
                File.WriteAllBytes(zipPath, bytes);

                string extractDir = Path.Combine(tempDir, "extracted");
                SafeExtractZip(zipPath, extractDir);

                string newExePath = Directory.GetFiles(extractDir, "ToMauScraper.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (newExePath == null)
                {
                    SetStatus("Cập nhật thất bại.", false);
                    MessageBox.Show("File cập nhật không hợp lệ — vui lòng tải thủ công.",
                        "Cập nhật thất bại", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    OpenExternalUrl(info.ReleaseUrl);
                    return;
                }
                string newConfigPath = Path.Combine(Path.GetDirectoryName(newExePath), "ToMauScraper.exe.config");
                string currentExePath = Application.ExecutablePath;
                string currentConfigPath = currentExePath + ".config";

                var sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("setlocal DisableDelayedExpansion");
                sb.AppendLine("for /L %%i in (1,1,15) do (");
                sb.AppendLine("  timeout /t 1 /nobreak >nul");
                sb.AppendLine("  copy /Y \"%TOMAU_NEW_EXE%\" \"%TOMAU_CUR_EXE%\" >nul 2>&1 && goto :copied");
                sb.AppendLine(")");
                sb.AppendLine("exit /b 1");
                sb.AppendLine(":copied");
                sb.AppendLine("if exist \"%TOMAU_NEW_CFG%\" copy /Y \"%TOMAU_NEW_CFG%\" \"%TOMAU_CUR_CFG%\" >nul 2>&1");
                sb.AppendLine("start \"\" \"%TOMAU_CUR_EXE%\"");
                sb.AppendLine("start \"\" /b cmd /c \"timeout /t 2 /nobreak >nul & rmdir /s /q \"%%TOMAU_TEMP_DIR%%\"\" >nul 2>&1");

                string batchPath = Path.Combine(tempDir, "apply_update.bat");
                File.WriteAllText(batchPath, sb.ToString(), Encoding.ASCII);

                var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{batchPath}\"\"")
                {
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                psi.EnvironmentVariables["TOMAU_NEW_EXE"] = newExePath;
                psi.EnvironmentVariables["TOMAU_CUR_EXE"] = currentExePath;
                psi.EnvironmentVariables["TOMAU_NEW_CFG"] = newConfigPath;
                psi.EnvironmentVariables["TOMAU_CUR_CFG"] = currentConfigPath;
                psi.EnvironmentVariables["TOMAU_TEMP_DIR"] = tempDir;

                Process.Start(psi);
                Application.Exit();
            }
            catch (Exception ex)
            {
                SetStatus("Cập nhật tự động thất bại.", false);
                MessageBox.Show($"Cập nhật tự động thất bại: {ex.Message}\nVui lòng tải thủ công.",
                    "Lỗi cập nhật", MessageBoxButtons.OK, MessageBoxIcon.Error);
                OpenExternalUrl(info.ReleaseUrl);
            }
        }

        private static void SafeExtractZip(string zipPath, string extractDir)
        {
            const int MaxEntries = 500;
            const long MaxTotalBytes = 200L * 1024 * 1024;

            Directory.CreateDirectory(extractDir);
            string fullRoot = Path.GetFullPath(extractDir);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                fullRoot += Path.DirectorySeparatorChar;

            using var archive = ZipFile.OpenRead(zipPath);
            if (archive.Entries.Count > MaxEntries)
                throw new InvalidDataException("Zip archive contains too many entries.");

            long totalBytes = 0;
            byte[] buffer = new byte[81920];
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                if (entry.Length > MaxTotalBytes)
                    throw new InvalidDataException("Zip archive exceeds maximum allowed size.");

                string destPath = Path.GetFullPath(Path.Combine(fullRoot, entry.FullName));
                if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Zip entry path traversal detected.");
                Directory.CreateDirectory(Path.GetDirectoryName(destPath));

                using var src = entry.Open();
                using var dst = File.Create(destPath);
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > MaxTotalBytes)
                        throw new InvalidDataException("Zip archive exceeds maximum allowed size.");
                    dst.Write(buffer, 0, read);
                }
            }
        }

        // ─── HTTP Setup ───────────────────────────────────────────────────────
        private static void SetupHttp()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            _http.DefaultRequestHeaders.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120 Safari/537.36");
            _http.DefaultRequestHeaders.Add("Accept-Language", "vi-VN,vi;q=0.9");
            _http.Timeout = TimeSpan.FromSeconds(20);
        }

        private bool _placeholderActive = true;
        private const string _placeholder = "Nhập từ khóa... (vd: xe tải, hoa, mèo)";

        // ─── UI Builder ───────────────────────────────────────────────────────
        private void BuildUI()
        {
            this.Text = "ToMau.vn Scraper";
            this.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            this.MinimumSize = new Size(920, 500);
            int initW = _settings.WindowWidth >= 920 ? _settings.WindowWidth : 1020;
            int initH = _settings.WindowHeight >= 500 ? _settings.WindowHeight : 720;
            this.Size = new Size(initW, initH);
            if (_settings.IsMaximized) this.WindowState = FormWindowState.Maximized;
            this.BackColor = Color.FromArgb(245, 245, 250);
            this.Font = new Font("Segoe UI", 9f);

            // Top panel
            topPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 60,
                BackColor = Color.FromArgb(52, 73, 94),
                Padding = new Padding(10, 10, 10, 10)
            };

            txtSearch = new TextBox
            {
                Location = new Point(12, 17),
                Width = 350,
                Height = 28,
                Font = new Font("Segoe UI", 10f),
                Text = _placeholder,
                ForeColor = Color.Gray,
                ImeMode = ImeMode.NoControl,
                TabStop = false // tránh form tự focus vào đây lúc load, xóa mất placeholder
            };

            // Gợi ý lịch sử tìm kiếm — dùng CustomSource nên không đụng tới bộ gõ IME
            _recentSearchSource = new AutoCompleteStringCollection();
            _recentSearchSource.AddRange(_settings.RecentSearches.ToArray());
            txtSearch.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
            txtSearch.AutoCompleteSource = AutoCompleteSource.CustomSource;
            txtSearch.AutoCompleteCustomSource = _recentSearchSource;

            // Placeholder dùng bool — không check ForeColor, tránh can thiệp IME tiếng Việt
            txtSearch.GotFocus += (s, e) =>
            {
                if (_placeholderActive)
                {
                    _placeholderActive = false;
                    txtSearch.Text = "";
                    txtSearch.ForeColor = Color.Black;
                }
            };
            txtSearch.LostFocus += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(txtSearch.Text))
                {
                    _placeholderActive = true;
                    txtSearch.Text = _placeholder;
                    txtSearch.ForeColor = Color.Gray;
                }
            };

            // Dùng KeyPress thay KeyDown — KeyDown suppress IME composition (Enter confirm)
            txtSearch.KeyPress += (s, e) =>
            {
                if (e.KeyChar == (char)Keys.Return)
                {
                    e.Handled = true;
                    BtnSearch_Click(null, null);
                }
            };

            btnSearch = new Button
            {
                Text = "🔍 Tìm kiếm",
                Location = new Point(370, 14),
                Size = new Size(105, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(41, 182, 246),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnSearch.FlatAppearance.BorderSize = 0;
            btnSearch.Click += BtnSearch_Click;

            btnRefresh = new Button
            {
                Text = "🔄 Làm mới",
                Location = new Point(483, 14),
                Size = new Size(95, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(230, 126, 34),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnRefresh.FlatAppearance.BorderSize = 0;
            btnRefresh.Click += BtnRefresh_Click;

            btnDownloadAll = new Button
            {
                Text = "⬇ Tải tất cả",
                Location = new Point(586, 14),
                Size = new Size(134, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(76, 175, 80),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Enabled = false
            };
            btnDownloadAll.FlatAppearance.BorderSize = 0;
            btnDownloadAll.Click += BtnDownloadAll_Click;

            btnFavorites = new Button
            {
                Text = "★ Yêu thích",
                Location = new Point(728, 14),
                Size = new Size(105, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(243, 156, 18),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnFavorites.FlatAppearance.BorderSize = 0;
            btnFavorites.Click += async (s, e) => await ShowFavoritesAsync();

            btnCancel = new Button
            {
                Text = "✖ Hủy",
                Location = new Point(841, 14),
                Size = new Size(76, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(231, 76, 60),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Visible = false
            };
            btnCancel.FlatAppearance.BorderSize = 0;
            btnCancel.Click += (s, e) => CancelActiveOperation();

            topPanel.Controls.AddRange(new Control[] { txtSearch, btnSearch, btnRefresh, btnDownloadAll, btnFavorites, btnCancel });
            this.Controls.Add(topPanel);

            // Status bar
            var statusPanel = new Panel { Dock = DockStyle.Bottom, Height = 28, BackColor = Color.FromArgb(236, 240, 241) };
            progressBar = new ProgressBar { Location = new Point(10, 5), Size = new Size(200, 18), Visible = false };
            lblStatus = new Label { Location = new Point(220, 6), AutoSize = true, ForeColor = Color.FromArgb(52, 73, 94) };
            var lnkCheckUpdate = new LinkLabel
            {
                Text = "Kiểm tra cập nhật  ",
                AutoSize = true,
                Dock = DockStyle.Right,
                TextAlign = ContentAlignment.MiddleRight,
                Padding = new Padding(0, 6, 12, 0),
                LinkColor = Color.FromArgb(41, 182, 246)
            };
            lnkCheckUpdate.Click += async (s, e) => await CheckForUpdatesAsync(manual: true);

            lnkClearCache = new LinkLabel
            {
                Text = "🗑 Dọn cache",
                AutoSize = true,
                Dock = DockStyle.Right,
                TextAlign = ContentAlignment.MiddleRight,
                Padding = new Padding(0, 6, 14, 0),
                LinkColor = Color.FromArgb(127, 140, 141)
            };
            lnkClearCache.Click += (s, e) => ClearDiskCacheWithConfirm();

            lnkCachedOffline = new LinkLabel
            {
                Text = "📦 Cache đã lưu",
                AutoSize = true,
                Dock = DockStyle.Right,
                TextAlign = ContentAlignment.MiddleRight,
                Padding = new Padding(0, 6, 14, 0),
                LinkColor = Color.FromArgb(52, 152, 219)
            };
            lnkCachedOffline.Click += async (s, e) => await ShowCachedSearchesDialogAsync();

            lnkOpenFolder = new LinkLabel
            {
                Text = "📂 Mở thư mục",
                AutoSize = true,
                Dock = DockStyle.Right,
                TextAlign = ContentAlignment.MiddleRight,
                Padding = new Padding(0, 6, 14, 0),
                LinkColor = Color.FromArgb(39, 174, 96),
                Visible = false
            };
            lnkOpenFolder.Click += (s, e) => OpenLastSavedFolder();

            statusPanel.Controls.AddRange(new Control[] { progressBar, lblStatus, lnkOpenFolder, lnkCachedOffline, lnkClearCache, lnkCheckUpdate });
            this.Controls.Add(statusPanel);

            // Filter & pagination bar (ẩn cho tới khi có kết quả)
            filterPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 38,
                BackColor = Color.FromArgb(236, 240, 241),
                Padding = new Padding(12, 5, 12, 5),
                Visible = false
            };

            var lblCat = new Label
            {
                Text = "Chủ đề:",
                Location = new Point(12, 10),
                AutoSize = true,
                ForeColor = Color.FromArgb(52, 73, 94)
            };

            cmbCategory = new ComboBox
            {
                Location = new Point(64, 7),
                Width = 200,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            cmbCategory.SelectedIndexChanged += async (s, e) =>
            {
                if (_suppressCategoryFilter) return;
                await ApplyCategoryFilterAsync(resetLimit: true);
            };

            lblFilterCount = new Label
            {
                Location = new Point(274, 10),
                AutoSize = true,
                ForeColor = Color.FromArgb(80, 95, 110)
            };

            btnLoadMore = new Button
            {
                Text = $"Xem thêm (+{PageSize})",
                Location = new Point(420, 6),
                Size = new Size(125, 26),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(41, 182, 246),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand,
                Visible = false
            };
            btnLoadMore.FlatAppearance.BorderSize = 0;
            btnLoadMore.Click += async (s, e) =>
            {
                _displayLimit += PageSize;
                await RenderMoreCardsAsync();
            };

            var rightActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Padding = new Padding(0, 2, 0, 0)
            };

            chkSelectAll = new CheckBox
            {
                Text = "Chọn tất cả",
                AutoSize = true,
                Margin = new Padding(0, 4, 10, 0),
                ForeColor = Color.FromArgb(52, 73, 94)
            };
            chkSelectAll.CheckedChanged += (s, e) =>
            {
                if (_suppressSelectAll) return;
                bool sel = chkSelectAll.Checked;
                foreach (var item in _filteredItems)
                    item.IsSelected = sel;
                foreach (Control card in flowPanel.Controls)
                {
                    var cb = card.Controls.OfType<CheckBox>().FirstOrDefault();
                    if (cb != null && cb.Checked != sel) cb.Checked = sel;
                }
                UpdateSelectionUI();
            };

            cmbPrintLayout = new ComboBox
            {
                Width = 76,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Margin = new Padding(0, 1, 6, 0)
            };
            cmbPrintLayout.Items.AddRange(new object[] { "1/trang", "2/trang", "4/trang" });
            cmbPrintLayout.SelectedIndex = 0;

            btnPrintSelected = new Button
            {
                Text = "🖨 In đã chọn (0)",
                Size = new Size(130, 26),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(155, 89, 182),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand,
                Enabled = false,
                Margin = new Padding(0)
            };
            btnPrintSelected.FlatAppearance.BorderSize = 0;
            btnPrintSelected.Click += async (s, e) => await PrintSelectedAsync();

            rightActions.Controls.AddRange(new Control[] { chkSelectAll, cmbPrintLayout, btnPrintSelected });
            filterPanel.Controls.AddRange(new Control[] { lblCat, cmbCategory, lblFilterCount, btnLoadMore, rightActions });
            this.Controls.Add(filterPanel);

            // Flow panel — Dock.Fill tự tính sau khi Top+Bottom đã dock
            flowPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(12, 14, 12, 20),
                BackColor = Color.FromArgb(222, 229, 240)
            };
            flowPanel.Resize += (s, e) => RecalculateScrollHeight();
            this.Controls.Add(flowPanel);

            // Đảm bảo thứ tự dock: topPanel trên cùng, filterPanel ngay dưới, flowPanel chiếm phần còn lại
            filterPanel.BringToFront();
            flowPanel.BringToFront();
        }

        // ─── Search ───────────────────────────────────────────────────────────
        private async void BtnSearch_Click(object sender, EventArgs e) => await DoSearchAsync(forceRefresh: false);

        private async void BtnRefresh_Click(object sender, EventArgs e) => await DoSearchAsync(forceRefresh: true);

        private async Task DoSearchAsync(bool forceRefresh)
        {
            // Nếu placeholder đang active hoặc text rỗng thì bỏ qua
            if (_placeholderActive) return;
            string kw = txtSearch.Text.Trim();
            if (string.IsNullOrEmpty(kw)) return;

            _searchCts?.Cancel();
            _thumbCts?.Cancel();
            using var cts = new CancellationTokenSource();
            _searchCts = cts;
            var ct = cts.Token;

            SetStatus("Đang tìm kiếm...", true);
            SetOperationBusy(true);
            filterPanel.Visible = false;
            ClearCards();
            flowPanel.AutoScrollPosition = new Point(0, 0);
            _allSearchItems.Clear();
            _filteredItems.Clear();
            _currentItems.Clear();

            try
            {
                int categoryCount;
                var cached = forceRefresh ? null : TryLoadCache(kw);
                if (cached != null)
                {
                    SetStatus($"(Cache) Đang nạp {cached.Items.Count} tranh...", true);
                    _allSearchItems.AddRange(cached.Items.Select(ci => new TrainhItem
                    {
                        Name = ci.Name,
                        Category = ci.Category,
                        PageUrl = ci.PageUrl,
                        ThumbnailUrl = ci.ThumbnailUrl
                    }));
                    categoryCount = cached.CategoryCount;
                }
                else
                {
                    // 1. Search page → get category URLs (có retry khi mạng chập chờn)
                    string encoded = Uri.EscapeDataString(kw);
                    string searchUrl = $"https://tomau.vn/?s={encoded.Replace("%20", "+")}";
                    using var searchResp = await GetWithRetryAsync(searchUrl, ct);
                    searchResp.EnsureSuccessStatusCode();
                    string searchHtml = await searchResp.Content.ReadAsStringAsync();
                    ct.ThrowIfCancellationRequested();

                    var categories = ParseSearchResults(searchHtml)
                        .Where(c => IsAllowedTomauUrl(c.Url))
                        .ToList();

                    if (categories.Count == 0)
                    {
                        if (!IsDisposed && !Disposing)
                            SetStatus($"Không tìm thấy kết quả nào cho \"{kw}\" (HTML={searchHtml.Length}b)", false);
                        return;
                    }

                    SetStatus($"Tìm thấy {categories.Count} chủ đề. Đang tải danh sách tranh...", true);
                    progressBar.Maximum = categories.Count;
                    progressBar.Value = 0;
                    progressBar.Visible = true;

                    // 2. Tải song song các chủ đề (giới hạn 5 request cùng lúc) — nhanh hơn
                    // nhiều so với tải tuần tự từng chủ đề một, nhất là khi từ khóa phổ biến
                    // khớp hàng chục chủ đề.
                    using var throttle = new SemaphoreSlim(5);
                    int done = 0;
                    var fetchTasks = categories.Select(async cat =>
                    {
                        await throttle.WaitAsync(ct);
                        try
                        {
                            using var catResp = await GetWithRetryAsync(cat.Url, ct);
                            if (!catResp.IsSuccessStatusCode) return new List<TrainhItem>();
                            string catHtml = await catResp.Content.ReadAsStringAsync();
                            var items = ParseCategoryItems(catHtml, cat.Name);
                            SafeInvoke(() =>
                            {
                                if (ct.IsCancellationRequested) return;
                                done++;
                                progressBar.Value = Math.Min(done, progressBar.Maximum);
                                SetStatus($"[{cat.Name}] → {items.Count} tranh ({done}/{categories.Count} chủ đề)", true);
                            });
                            return items;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            SafeInvoke(() =>
                            {
                                if (ct.IsCancellationRequested) return;
                                done++;
                                progressBar.Value = Math.Min(done, progressBar.Maximum);
                            });
                            return new List<TrainhItem>();
                        }
                        finally
                        {
                            throttle.Release();
                        }
                    });
                    var fetchResults = await Task.WhenAll(fetchTasks);
                    ct.ThrowIfCancellationRequested();

                    foreach (var items in fetchResults)
                        _allSearchItems.AddRange(items);

                    categoryCount = categories.Count;
                    if (_allSearchItems.Count > 0)
                        SaveCache(kw, _allSearchItems, categoryCount);
                }

                // 3. Render thumbnails
                PopulateCategoryFilter();
                await ApplyCategoryFilterAsync(resetLimit: true, externalCt: ct);
                if (ct.IsCancellationRequested || IsDisposed) return;

                flowPanel.AutoScrollPosition = new Point(0, 0);
                string cacheTag = cached != null ? " (cache)" : "";
                SetStatus($"✔ Tìm thấy {_allSearchItems.Count} tranh từ {categoryCount} chủ đề{cacheTag}", false);
                AddToRecentSearches(kw);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (ReferenceEquals(_searchCts, cts) && !IsDisposed)
                    SetStatus("Đã hủy tìm kiếm.", false);
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_searchCts, cts) && !IsDisposed)
                {
                    // Stale cache fallback khi tomau.vn không kết nối được hoặc timeout
                    var stale = TryLoadCache(kw, ignoreTtl: true);
                    if (stale != null && stale.Items.Count > 0)
                    {
                        _allSearchItems.Clear();
                        _allSearchItems.AddRange(stale.Items.Select(ci => new TrainhItem
                        {
                            Name = ci.Name,
                            Category = ci.Category,
                            PageUrl = ci.PageUrl,
                            ThumbnailUrl = ci.ThumbnailUrl
                        }));
                        PopulateCategoryFilter();
                        await ApplyCategoryFilterAsync(resetLimit: true, externalCt: ct);
                        if (!ct.IsCancellationRequested && !IsDisposed)
                            SetStatus($"⚠ tomau.vn không phản hồi — đang hiển thị {stale.Items.Count} tranh từ cache cũ", false);
                    }
                    else
                    {
                        SetStatus(DescribeNetworkError(ex), false);
                    }
                }
            }
            finally
            {
                if (ReferenceEquals(_searchCts, cts))
                {
                    _searchCts = null;
                    RefreshBusyState();
                }
            }
        }

        // ─── Diễn giải lỗi mạng thành thông báo dễ hiểu ────────────────────────
        private static string DescribeNetworkError(Exception ex)
        {
            switch (ex)
            {
                case TaskCanceledException _:
                    return "⚠ Hết thời gian chờ — tomau.vn phản hồi quá lâu hoặc mất kết nối mạng.";
                case HttpRequestException _:
                    return "⚠ Không kết nối được tomau.vn — kiểm tra Internet hoặc thử lại sau.";
                default:
                    return $"Lỗi: {ex.Message}";
            }
        }

        // ─── Parse search results → list of category links ────────────────────
        private List<(string Name, string Url)> ParseSearchResults(string html)
        {
            var results = new List<(string, string)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Structure on search page:
            // <li>
            //   <a href="URL"><img ...></a>
            //   <a href="URL">Name</a>
            // </li>
            // Extract all tomau.vn internal links with text content
            var matches = Regex.Matches(html,
                @"href=""(https://tomau\.vn/to-mau-[^""#?]+?)""[^>]*>\s*([^<]{3,}?)\s*</a>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            foreach (Match m in matches)
            {
                string url = m.Groups[1].Value.Trim().TrimEnd('/') + "/";
                string name = HtmlDecode(m.Groups[2].Value.Trim());
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (name.Length > 80) continue; // skip garbage
                if (!seen.Add(url)) continue;
                results.Add((name, url));
            }
            return results;
        }

        // ─── Parse category page → list of TrainhItem ─────────────────────────
        private List<TrainhItem> ParseCategoryItems(string html, string category)
        {
            var items = new List<TrainhItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Each item block (simplified — match img src + surrounding anchor href):
            // <a href="PAGE_URL"><img src="THUMB_URL" title="NAME" ...></a>
            var matches = Regex.Matches(html,
                @"<a\s[^>]*href=""(https://tomau\.vn/to-mau-[^/""]+/[^""]+)""[^>]*>\s*<img\s[^>]*src=""([^""]+)""[^>]*title=""([^""]+)""",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            foreach (Match m in matches)
            {
                string pageUrl = m.Groups[1].Value.Trim();
                string imgUrl  = m.Groups[2].Value.Trim();
                string name    = HtmlDecode(m.Groups[3].Value.Trim());

                if (!imgUrl.Contains("wp-content/uploads")) continue;
                if (imgUrl.Contains("logo")) continue;
                if (!seen.Add(imgUrl)) continue;

                items.Add(new TrainhItem
                {
                    Name         = name,
                    PageUrl      = pageUrl,
                    ThumbnailUrl = imgUrl,
                    Category     = category
                });
            }

            // fallback: img without title attribute
            if (items.Count == 0)
            {
                var fb = Regex.Matches(html,
                    @"<a\s[^>]*href=""(https://tomau\.vn/to-mau-[^/""]+/[^""]+)""[^>]*>\s*<img\s[^>]*src=""([^""]+)""",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline);

                foreach (Match m in fb)
                {
                    string pageUrl = m.Groups[1].Value.Trim();
                    string imgUrl  = m.Groups[2].Value.Trim();
                    if (!imgUrl.Contains("wp-content/uploads")) continue;
                    if (imgUrl.Contains("logo")) continue;
                    if (!seen.Add(imgUrl)) continue;

                    // derive name from URL
                    string slug = Uri.UnescapeDataString(pageUrl.TrimEnd('/').Split('/').Last())
                                     .Replace("-", " ");
                    items.Add(new TrainhItem
                    {
                        Name         = slug,
                        PageUrl      = pageUrl,
                        ThumbnailUrl = imgUrl,
                        Category     = category
                    });
                }
            }

            return items;
        }

        private void PopulateCategoryFilter()
        {
            _suppressCategoryFilter = true;
            try
            {
                cmbCategory.Items.Clear();
                cmbCategory.Items.Add("Tất cả chủ đề");
                foreach (var cat in _allSearchItems
                    .Select(i => i.Category)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    cmbCategory.Items.Add(cat);
                }
                cmbCategory.SelectedIndex = 0;
                filterPanel.Visible = _allSearchItems.Count > 0;
            }
            finally
            {
                _suppressCategoryFilter = false;
            }
        }

        private async Task ApplyCategoryFilterAsync(bool resetLimit, CancellationToken externalCt = default)
        {
            if (resetLimit) _displayLimit = PageSize;

            string selected = cmbCategory.SelectedIndex > 0 ? cmbCategory.SelectedItem?.ToString() : null;
            _filteredItems = string.IsNullOrEmpty(selected)
                ? _allSearchItems.ToList()
                : _allSearchItems.Where(i => string.Equals(i.Category, selected, StringComparison.OrdinalIgnoreCase)).ToList();

            _thumbCts?.Cancel();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _thumbCts = cts;
            var ct = cts.Token;

            ClearCards();
            _currentItems = _filteredItems.Take(_displayLimit).ToList();
            UpdateFilterStatus();
            SetOperationBusy(true);

            try
            {
                SetStatus($"Đang tải {_currentItems.Count} thumbnail...", true);
                progressBar.Maximum = Math.Max(1, _currentItems.Count);
                progressBar.Value = 0;
                progressBar.Visible = _currentItems.Count > 0;

                await LoadThumbnailsAsync(_currentItems, ct);
                if (!ct.IsCancellationRequested && !IsDisposed)
                    SetStatus($"✔ Hiển thị {_currentItems.Count}/{_filteredItems.Count} tranh", false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (ReferenceEquals(_thumbCts, cts) && !IsDisposed)
                    SetStatus("Đã hủy tải thumbnail.", false);
            }
            finally
            {
                if (ReferenceEquals(_thumbCts, cts))
                {
                    _thumbCts = null;
                    RefreshBusyState();
                }
            }
        }

        private async Task RenderMoreCardsAsync()
        {
            int alreadyShown = _currentItems.Count;
            var nextSlice = _filteredItems.Skip(alreadyShown).Take(PageSize).ToList();
            if (nextSlice.Count == 0) return;

            _currentItems.AddRange(nextSlice);
            UpdateFilterStatus();

            _thumbCts?.Cancel();
            using var cts = new CancellationTokenSource();
            _thumbCts = cts;
            var ct = cts.Token;
            SetOperationBusy(true);

            try
            {
                SetStatus($"Đang tải thêm {nextSlice.Count} thumbnail...", true);
                progressBar.Maximum = Math.Max(1, nextSlice.Count);
                progressBar.Value = 0;
                progressBar.Visible = true;

                await LoadThumbnailsAsync(nextSlice, ct);
                if (!ct.IsCancellationRequested && !IsDisposed)
                    SetStatus($"✔ Hiển thị {_currentItems.Count}/{_filteredItems.Count} tranh", false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (ReferenceEquals(_thumbCts, cts) && !IsDisposed)
                    SetStatus("Đã hủy tải thumbnail.", false);
            }
            finally
            {
                if (ReferenceEquals(_thumbCts, cts))
                {
                    _thumbCts = null;
                    RefreshBusyState();
                }
            }
        }

        private void UpdateFilterStatus()
        {
            lblFilterCount.Text = $"Hiển thị {_currentItems.Count} / {_filteredItems.Count} tranh";
            int remaining = _filteredItems.Count - _currentItems.Count;
            btnLoadMore.Visible = remaining > 0;
            if (remaining > 0)
            {
                btnLoadMore.Text = $"Xem thêm (+{Math.Min(PageSize, remaining)})";
                btnLoadMore.Left = lblFilterCount.Right + 10;
            }
            UpdateSelectionUI();
        }

        private void UpdateSelectionUI()
        {
            int selectedCount = _filteredItems.Count(i => i.IsSelected);
            btnPrintSelected.Text = $"🖨 In đã chọn ({selectedCount})";
            btnPrintSelected.Enabled = selectedCount > 0;
            btnDownloadAll.Text = selectedCount > 0 ? $"⬇ Tải đã chọn ({selectedCount})" : "⬇ Tải tất cả";

            _suppressSelectAll = true;
            try
            {
                chkSelectAll.Checked = _filteredItems.Count > 0 && selectedCount == _filteredItems.Count;
            }
            finally
            {
                _suppressSelectAll = false;
            }
        }

        // ─── Load thumbnails async ─────────────────────────────────────────────
        private async Task LoadThumbnailsAsync(IReadOnlyList<TrainhItem> itemsToRender, CancellationToken ct)
        {
            var cards = new List<(TrainhItem Item, Panel Card)>(itemsToRender.Count);
            flowPanel.SuspendLayout();
            try
            {
                foreach (var item in itemsToRender)
                {
                    var card = CreateCard(item);
                    cards.Add((item, card));
                    flowPanel.Controls.Add(card);
                }
            }
            finally
            {
                flowPanel.ResumeLayout();
            }

            RecalculateScrollHeight();

            int loaded = 0;
            using var throttle = new SemaphoreSlim(6);
            var tasks = cards.Select(pair => Task.Run(async () =>
            {
                await throttle.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested) return;
                    if (!IsSafeHttpUrl(pair.Item.ThumbnailUrl)) return;

                    Bitmap bmp = LoadThumbFromDiskCache(pair.Item.ThumbnailUrl);
                    if (bmp == null)
                    {
                        using var resp = await GetWithRetryAsync(pair.Item.ThumbnailUrl, ct).ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode) return;
                        var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        using var ms = new MemoryStream(bytes);
                        using var original = Image.FromStream(ms);
                        bmp = CompressForCache(original);
                        SaveThumbToDiskCache(bmp, pair.Item.ThumbnailUrl);
                    }

                    if (ct.IsCancellationRequested)
                    {
                        bmp.Dispose();
                        return;
                    }

                    bool assigned = false;
                    SafeInvoke(() =>
                    {
                        if (ct.IsCancellationRequested || pair.Card.IsDisposed) return;
                        var pb = pair.Card.Controls.OfType<PictureBox>().FirstOrDefault();
                        if (pb != null)
                        {
                            pair.Item.Thumbnail = bmp;
                            pb.Image = bmp;
                            pb.Invalidate();
                            assigned = true;
                        }
                        loaded++;
                        progressBar.Value = Math.Min(loaded, progressBar.Maximum);
                    });
                    if (!assigned) bmp.Dispose();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch { /* skip failed thumbnails */ }
                finally
                {
                    throttle.Release();
                }
            }, ct));

            await Task.WhenAll(tasks);
            ct.ThrowIfCancellationRequested();
        }

        private void ClearCards()
        {
            flowPanel.SuspendLayout();
            try
            {
                while (flowPanel.Controls.Count > 0)
                    flowPanel.Controls[0].Dispose();
            }
            finally
            {
                flowPanel.ResumeLayout();
            }

            foreach (var item in _currentItems)
            {
                item.Thumbnail?.Dispose();
                item.Thumbnail = null;
            }
        }

        // ─── Tính chiều cao cuộn thủ công ───────────────────────────────────────
        // FlowLayoutPanel.AutoScroll tự tính chiều cao cuộn không đáng tin cậy khi
        // Padding/Margin không đồng nhất (đã gặp bug bỏ qua Padding.Top, và bug cắt
        // mất hàng cuối) — nên tự tính rows × row-height và set AutoScrollMinSize
        // trực tiếp, không phụ thuộc cơ chế tự động của control.
        private const int CardOuterWidth = 170 + 8 + 8;   // Size.Width + Margin trái/phải
        private const int CardOuterHeight = 210 + 60 + 8; // Size.Height + Margin trên/dưới

        private void RecalculateScrollHeight()
        {
            if (_currentItems.Count == 0) return;

            int usableWidth = Math.Max(CardOuterWidth, flowPanel.ClientSize.Width - flowPanel.Padding.Horizontal);
            int columns = Math.Max(1, usableWidth / CardOuterWidth);
            int rows = (int)Math.Ceiling(_currentItems.Count / (double)columns);
            int neededHeight = rows * CardOuterHeight + flowPanel.Padding.Vertical + 20; // đệm an toàn

            flowPanel.AutoScrollMinSize = new Size(0, neededHeight);
        }

        // ─── Card builder ─────────────────────────────────────────────────────
        private Panel CreateCard(TrainhItem item)
        {
            var card = new Panel
            {
                Size = new Size(170, 210),
                BackColor = Color.White,
                Cursor = Cursors.Hand,
                Margin = new Padding(8, 60, 8, 8),
                Tag = item
            };
            card.Paint += Card_Paint;

            var pb = new PictureBox
            {
                Location = new Point(5, 5),
                Size = new Size(160, 145),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.FromArgb(245, 245, 245)
            };
            card.Controls.Add(pb);

            var chkSelect = new CheckBox
            {
                Location = new Point(8, 8),
                Size = new Size(16, 16),
                BackColor = Color.White,
                Checked = item.IsSelected,
                Cursor = Cursors.Hand
            };
            chkSelect.CheckedChanged += (s, e) =>
            {
                item.IsSelected = chkSelect.Checked;
                UpdateSelectionUI();
            };
            card.Controls.Add(chkSelect);
            chkSelect.BringToFront();

            bool isFav = IsFavorite(item);
            var btnFav = new Button
            {
                Text = isFav ? "★" : "☆",
                Location = new Point(140, 6),
                Size = new Size(24, 22),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.White,
                ForeColor = isFav ? Color.FromArgb(243, 156, 18) : Color.Gray,
                Font = CardButtonFont,
                Cursor = Cursors.Hand
            };
            btnFav.FlatAppearance.BorderSize = 0;
            btnFav.Click += (s, e) =>
            {
                bool nowFav = ToggleFavorite(item);
                btnFav.Text = nowFav ? "★" : "☆";
                btnFav.ForeColor = nowFav ? Color.FromArgb(243, 156, 18) : Color.Gray;
            };
            card.Controls.Add(btnFav);
            btnFav.BringToFront();

            var lblName = new Label
            {
                Text = item.Name,
                Location = new Point(5, 153),
                Size = new Size(160, 30),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = CardNameFont,
                ForeColor = Color.FromArgb(44, 62, 80)
            };
            card.Controls.Add(lblName);

            var btnDl = new Button
            {
                Text = "⬇ Tải về",
                Location = new Point(5, 186),
                Size = new Size(78, 22),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(41, 182, 246),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand,
                Tag = item
            };
            btnDl.FlatAppearance.BorderSize = 0;
            btnDl.Click += async (s, e) => await DownloadSingleAsync(item);
            card.Controls.Add(btnDl);

            var btnPrint = new Button
            {
                Text = "🖨 In",
                Location = new Point(87, 186),
                Size = new Size(78, 22),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(155, 89, 182),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand,
                Tag = item
            };
            btnPrint.FlatAppearance.BorderSize = 0;
            btnPrint.Click += async (s, e) => await PrintItemAsync(item);
            card.Controls.Add(btnPrint);

            // Click ảnh = xem trước cỡ lớn ngay trong app
            pb.Click += (s, e) => ShowImagePreview(item);

            return card;
        }

        private void Card_Paint(object sender, PaintEventArgs e)
        {
            var p = sender as Panel;
            ControlPaint.DrawBorder(e.Graphics, p.ClientRectangle,
                Color.FromArgb(220, 220, 230), 1, ButtonBorderStyle.Solid,
                Color.FromArgb(220, 220, 230), 1, ButtonBorderStyle.Solid,
                Color.FromArgb(220, 220, 230), 1, ButtonBorderStyle.Solid,
                Color.FromArgb(220, 220, 230), 1, ButtonBorderStyle.Solid);
        }

        // ─── Download single ──────────────────────────────────────────────────
        private async Task DownloadSingleAsync(TrainhItem item, IWin32Window owner = null)
        {
            var effectiveOwner = owner ?? this;
            using var dlg = new FolderBrowserDialog { Description = "Chọn thư mục lưu ảnh" };
            if (!string.IsNullOrEmpty(_settings.LastDownloadFolder) && Directory.Exists(_settings.LastDownloadFolder))
                dlg.SelectedPath = _settings.LastDownloadFolder;
            if (dlg.ShowDialog(effectiveOwner) != DialogResult.OK) return;

            _settings.LastDownloadFolder = dlg.SelectedPath;
            SaveSettings(_settings);

            try
            {
                SetStatus($"Đang tải: {item.Name}...", true);
                string savedPath = await DownloadItemAsync(item, dlg.SelectedPath);
                if (IsDisposed || Disposing) return;
                ShowOpenFolderLink(savedPath);
                SetStatus($"✔ Đã tải: {item.Name}", false);
            }
            catch (Exception ex)
            {
                if (IsDisposed || Disposing) return;
                SetStatus("Lỗi tải ảnh.", false);
                var msgOwner = (effectiveOwner is Control oc && oc.IsDisposed) ? this : effectiveOwner;
                MessageBox.Show(msgOwner, $"Không tải được ảnh: {ex.Message}", "Lỗi",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                RefreshBusyState();
            }
        }

        // ─── Xem trước ảnh cỡ lớn ngay trong app ────────────────────────────────
        private void ShowImagePreview(TrainhItem initialItem)
        {
            var list = _filteredItems.Count > 0 ? _filteredItems : _currentItems;
            int currentIndex = list.IndexOf(initialItem);
            if (currentIndex < 0) currentIndex = 0;

            using var previewForm = new Form
            {
                Text = initialItem.Name,
                Size = new Size(760, 780),
                StartPosition = FormStartPosition.CenterParent,
                Icon = this.Icon,
                MinimumSize = new Size(460, 420),
                KeyPreview = true
            };

            Bitmap fullResBmp = null;
            CancellationTokenSource loadCts = null;

            var pbFull = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Black,
                Image = initialItem.Thumbnail
            };

            var bottomBar = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 40,
                BackColor = Color.FromArgb(52, 73, 94),
                Padding = new Padding(6)
            };

            var btnPrev = new Button
            {
                Text = "◀ Trước",
                Location = new Point(8, 5),
                Size = new Size(84, 30),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(72, 96, 120),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand
            };
            btnPrev.FlatAppearance.BorderSize = 0;

            var btnNext = new Button
            {
                Text = "Sau ▶",
                Location = new Point(98, 5),
                Size = new Size(84, 30),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(72, 96, 120),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand
            };
            btnNext.FlatAppearance.BorderSize = 0;

            var btnPreviewDl = new Button
            {
                Text = "⬇ Tải về",
                Location = new Point(196, 5),
                Size = new Size(90, 30),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(76, 175, 80),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand
            };
            btnPreviewDl.FlatAppearance.BorderSize = 0;

            var btnPreviewPrint = new Button
            {
                Text = "🖨 In",
                Location = new Point(292, 5),
                Size = new Size(78, 30),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(155, 89, 182),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand
            };
            btnPreviewPrint.FlatAppearance.BorderSize = 0;

            var btnOpenPage = new Button
            {
                Text = "🌐 Mở trang gốc",
                Dock = DockStyle.Right,
                Width = 130,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(41, 182, 246),
                ForeColor = Color.White,
                Font = CardButtonFont,
                Cursor = Cursors.Hand
            };
            btnOpenPage.FlatAppearance.BorderSize = 0;

            bottomBar.Controls.AddRange(new Control[] { btnPrev, btnNext, btnPreviewDl, btnPreviewPrint, btnOpenPage });
            previewForm.Controls.Add(pbFull);
            previewForm.Controls.Add(bottomBar);

            TrainhItem CurrentItem() => list.Count > 0 ? list[currentIndex] : initialItem;

            async void LoadCurrentPreview()
            {
                var item = CurrentItem();
                previewForm.Text = list.Count > 1
                    ? $"{item.Name} ({currentIndex + 1}/{list.Count})"
                    : item.Name;
                btnPrev.Enabled = currentIndex > 0;
                btnNext.Enabled = currentIndex < list.Count - 1;

                pbFull.Image = item.Thumbnail;
                fullResBmp?.Dispose();
                fullResBmp = null;

                loadCts?.Cancel();
                var myCts = new CancellationTokenSource();
                loadCts = myCts;
                try
                {
                    var (bytes, _) = await DownloadBestImageBytesAsync(item, myCts.Token);
                    if (bytes == null || myCts.IsCancellationRequested || previewForm.IsDisposed) return;

                    using var ms = new MemoryStream(bytes);
                    using var img = Image.FromStream(ms);
                    var bmp = new Bitmap(img);
                    if (myCts.IsCancellationRequested || previewForm.IsDisposed)
                    {
                        bmp.Dispose();
                        return;
                    }
                    fullResBmp = bmp;
                    pbFull.Image = fullResBmp;
                }
                catch { /* giữ nguyên thumbnail nếu tải full-res lỗi */ }
                finally
                {
                    if (ReferenceEquals(loadCts, myCts)) loadCts = null;
                    myCts.Dispose();
                }
            }

            btnPrev.Click += (s, e) => { if (currentIndex > 0) { currentIndex--; LoadCurrentPreview(); } };
            btnNext.Click += (s, e) => { if (currentIndex < list.Count - 1) { currentIndex++; LoadCurrentPreview(); } };
            btnOpenPage.Click += (s, e) => OpenExternalUrl(CurrentItem().PageUrl);
            btnPreviewDl.Click += async (s, e) => await DownloadSingleAsync(CurrentItem(), previewForm);
            btnPreviewPrint.Click += async (s, e) => await PrintItemAsync(CurrentItem(), previewForm);

            previewForm.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Left && btnPrev.Enabled) { e.Handled = true; btnPrev.PerformClick(); }
                else if (e.KeyCode == Keys.Right && btnNext.Enabled) { e.Handled = true; btnNext.PerformClick(); }
                else if (e.KeyCode == Keys.Escape) { e.Handled = true; previewForm.Close(); }
            };

            previewForm.Shown += (s, e) => LoadCurrentPreview();
            previewForm.FormClosed += (s, e) =>
            {
                loadCts?.Cancel();
                pbFull.Image = null;
                fullResBmp?.Dispose();
            };

            previewForm.ShowDialog(this);
        }

        // ─── In trực tiếp ──────────────────────────────────────────────────────
        // Dùng PrintDocument + PrintPreviewDialog của WinForms: xem trước, đổi
        // orientation/margin qua Page Setup, rồi in — không phụ thuộc app ảnh mặc định.
        private async Task PrintItemAsync(TrainhItem item, IWin32Window owner = null)
        {
            var effectiveOwner = owner ?? this;
            SetStatus($"Đang chuẩn bị in: {item.Name}...", true);
            try
            {
                var (bytes, _) = await DownloadBestImageBytesAsync(item);
                if (effectiveOwner is Control ownerCtrl && ownerCtrl.IsDisposed) return;

                if (bytes == null)
                {
                    SetStatus($"Không tải được ảnh để in: {item.Name}", false);
                    MessageBox.Show(effectiveOwner, $"Không tải được ảnh để in: {item.Name}", "Lỗi",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                using var ms = new MemoryStream(bytes);
                using var bmp = new Bitmap(ms);

                using var printDoc = new PrintDocument();
                printDoc.DocumentName = item.Name;
                printDoc.DefaultPageSettings.Landscape = bmp.Width > bmp.Height;
                // Mặc định in 1 mặt — tránh máy in tự quét/in 2 mặt gây chậm
                if (printDoc.PrinterSettings.CanDuplex)
                    printDoc.PrinterSettings.Duplex = Duplex.Simplex;
                printDoc.PrintPage += (s, e) =>
                {
                    var bounds = e.MarginBounds;
                    float scale = Math.Min((float)bounds.Width / bmp.Width, (float)bounds.Height / bmp.Height);
                    int w = (int)(bmp.Width * scale);
                    int h = (int)(bmp.Height * scale);
                    int x = bounds.X + (bounds.Width - w) / 2;
                    int y = bounds.Y + (bounds.Height - h) / 2;
                    e.Graphics.DrawImage(bmp, x, y, w, h);
                };

                using var previewDlg = new PrintPreviewDialog
                {
                    Document = printDoc,
                    Width = 800,
                    Height = 700,
                    StartPosition = FormStartPosition.CenterScreen
                };
                previewDlg.ShowDialog(effectiveOwner);
                SetStatus($"Đóng xem trước: {item.Name}", false);
            }
            catch (Exception ex)
            {
                if (!(effectiveOwner is Control oc && oc.IsDisposed))
                {
                    SetStatus($"Lỗi khi in: {ex.Message}", false);
                    MessageBox.Show(effectiveOwner, $"Lỗi khi in: {ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            finally
            {
                RefreshBusyState();
            }
        }

        // ─── Download All ─────────────────────────────────────────────────────
        private async void BtnDownloadAll_Click(object sender, EventArgs e)
        {
            var selected = _filteredItems.Where(i => i.IsSelected).ToList();
            var itemsSnapshot = selected.Count > 0
                ? selected
                : (_filteredItems.Count > 0 ? _filteredItems.ToList() : _currentItems.ToList());
            if (itemsSnapshot.Count == 0) return;

            using var dlg = new FolderBrowserDialog { Description = "Chọn thư mục lưu tất cả ảnh" };
            if (!string.IsNullOrEmpty(_settings.LastDownloadFolder) && Directory.Exists(_settings.LastDownloadFolder))
                dlg.SelectedPath = _settings.LastDownloadFolder;
            if (dlg.ShowDialog() != DialogResult.OK) return;

            _settings.LastDownloadFolder = dlg.SelectedPath;
            SaveSettings(_settings);

            _downloadCts?.Cancel();
            using var dlCts = new CancellationTokenSource();
            _downloadCts = dlCts;
            var ct = dlCts.Token;
            SetOperationBusy(true);
            progressBar.Maximum = itemsSnapshot.Count;
            progressBar.Value = 0;
            SetStatus($"Đang tải... 0/{itemsSnapshot.Count}", true);

            int ok = 0, fail = 0;
            try
            {
                using var throttle = new SemaphoreSlim(4);
                var tasks = itemsSnapshot.Select(item => Task.Run(async () =>
                {
                    await throttle.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (ct.IsCancellationRequested) return;
                        await DownloadItemAsync(item, dlg.SelectedPath, ct).ConfigureAwait(false);
                        Interlocked.Increment(ref ok);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        Interlocked.Increment(ref fail);
                    }
                    finally
                    {
                        throttle.Release();
                        int doneCount = Volatile.Read(ref ok) + Volatile.Read(ref fail);
                        int okCount = Volatile.Read(ref ok);
                        SafeInvoke(() =>
                        {
                            if (ct.IsCancellationRequested || IsDisposed || Disposing) return;
                            progressBar.Value = Math.Min(doneCount, progressBar.Maximum);
                            lblStatus.Text = $"Đang tải... {okCount}/{itemsSnapshot.Count}";
                        });
                    }
                }, ct));

                await Task.WhenAll(tasks);
            ct.ThrowIfCancellationRequested();

                if (IsDisposed || Disposing) return;
                ShowOpenFolderLink(dlg.SelectedPath);
                SetStatus($"✔ Hoàn thành: {ok} ảnh, {fail} lỗi", false);
                MessageBox.Show($"Tải xong!\n✔ Thành công: {ok}\n✖ Lỗi: {fail}", "Kết quả",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!IsDisposed && !Disposing)
                {
                    if (ok > 0) ShowOpenFolderLink(dlg.SelectedPath);
                    SetStatus($"Đã hủy tải (đã lưu {ok} ảnh).", false);
                }
            }
            finally
            {
                if (ReferenceEquals(_downloadCts, dlCts))
                {
                    _downloadCts = null;
                    RefreshBusyState();
                }
            }
        }

        private async Task PrintSelectedAsync()
        {
            var selected = _filteredItems.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0) return;

            int perPage = cmbPrintLayout.SelectedIndex switch { 1 => 2, 2 => 4, _ => 1 };

            _downloadCts?.Cancel();
            using var cts = new CancellationTokenSource();
            _downloadCts = cts;
            var ct = cts.Token;

            SetOperationBusy(true);
            progressBar.Maximum = selected.Count;
            progressBar.Value = 0;
            SetStatus($"Đang tải {selected.Count} tranh để in...", true);

            var orderedResults = new Bitmap[selected.Count];
            var bitmaps = new List<Bitmap>();
            try
            {
                using var throttle = new SemaphoreSlim(4);
                int done = 0;
                var tasks = selected.Select((item, idx) => Task.Run(async () =>
                {
                    await throttle.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (ct.IsCancellationRequested) return;
                        var (bytes, _) = await DownloadBestImageBytesAsync(item, ct).ConfigureAwait(false);
                        if (bytes != null)
                        {
                            using var ms = new MemoryStream(bytes);
                            using var img = Image.FromStream(ms);
                            orderedResults[idx] = new Bitmap(img);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { }
                    finally
                    {
                        throttle.Release();
                        int cur = Interlocked.Increment(ref done);
                        SafeInvoke(() =>
                        {
                            if (!ct.IsCancellationRequested && !IsDisposed)
                                progressBar.Value = Math.Min(cur, progressBar.Maximum);
                        });
                    }
                }, ct));

                await Task.WhenAll(tasks);
            ct.ThrowIfCancellationRequested();
                ct.ThrowIfCancellationRequested();

                foreach (var b in orderedResults)
                {
                    if (b != null) bitmaps.Add(b);
                }

                if (bitmaps.Count == 0)
                {
                    MessageBox.Show("Không tải được ảnh nào để in.", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                int totalPages = (int)Math.Ceiling(bitmaps.Count / (double)perPage);
                int pageIndex = 0;

                using var printDoc = new PrintDocument();
                printDoc.DocumentName = $"ToMau ({bitmaps.Count} tranh)";
                if (printDoc.PrinterSettings.CanDuplex)
                    printDoc.PrinterSettings.Duplex = Duplex.Simplex;

                printDoc.BeginPrint += (s, e) => pageIndex = 0;
                printDoc.QueryPageSettings += (s, e) =>
                {
                    if (perPage == 2)
                        e.PageSettings.Landscape = true;
                    else if (perPage == 1 && pageIndex < bitmaps.Count)
                        e.PageSettings.Landscape = bitmaps[pageIndex].Width > bitmaps[pageIndex].Height;
                    else
                        e.PageSettings.Landscape = false;
                };

                printDoc.PrintPage += (s, e) =>
                {
                    var bounds = e.MarginBounds;
                    int cols = perPage == 1 ? 1 : 2;
                    int rows = perPage == 4 ? 2 : 1;
                    int gap = perPage == 1 ? 0 : 12;
                    int cellW = (bounds.Width - gap * (cols - 1)) / cols;
                    int cellH = (bounds.Height - gap * (rows - 1)) / rows;

                    for (int slot = 0; slot < perPage; slot++)
                    {
                        int imgIdx = pageIndex * perPage + slot;
                        if (imgIdx >= bitmaps.Count) break;

                        var bmp = bitmaps[imgIdx];
                        int col = slot % cols;
                        int row = slot / cols;
                        int cellX = bounds.X + col * (cellW + gap);
                        int cellY = bounds.Y + row * (cellH + gap);

                        float scale = Math.Min((float)cellW / bmp.Width, (float)cellH / bmp.Height);
                        int w = (int)(bmp.Width * scale);
                        int h = (int)(bmp.Height * scale);
                        int x = cellX + (cellW - w) / 2;
                        int y = cellY + (cellH - h) / 2;
                        e.Graphics.DrawImage(bmp, x, y, w, h);
                    }

                    pageIndex++;
                    e.HasMorePages = pageIndex < totalPages;
                };

                using var previewDlg = new PrintPreviewDialog
                {
                    Document = printDoc,
                    Width = 860,
                    Height = 720,
                    StartPosition = FormStartPosition.CenterScreen
                };
                previewDlg.ShowDialog(this);
                SetStatus($"Đóng xem trước in {bitmaps.Count} tranh ({totalPages} trang).", false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!IsDisposed && !Disposing)
                    SetStatus("Đã hủy chuẩn bị in.", false);
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing)
                    MessageBox.Show($"Lỗi khi in: {ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                foreach (var b in orderedResults) b?.Dispose();
                if (ReferenceEquals(_downloadCts, cts))
                {
                    _downloadCts = null;
                    RefreshBusyState();
                }
            }
        }

        // ─── Yêu thích (★) ────────────────────────────────────────────────────
        private static string FavoritesPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToMauScraper", "favorites.json");

        private static List<CachedItem> LoadFavorites()
        {
            try
            {
                if (!File.Exists(FavoritesPath)) return new List<CachedItem>();
                using var fs = File.OpenRead(FavoritesPath);
                var serializer = new DataContractJsonSerializer(typeof(List<CachedItem>));
                return (List<CachedItem>)serializer.ReadObject(fs) ?? new List<CachedItem>();
            }
            catch
            {
                return new List<CachedItem>();
            }
        }

        private static void SaveFavorites(List<CachedItem> favorites)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FavoritesPath));
                using var fs = File.Create(FavoritesPath);
                var serializer = new DataContractJsonSerializer(typeof(List<CachedItem>));
                serializer.WriteObject(fs, favorites);
            }
            catch { }
        }

        private bool IsFavorite(TrainhItem item) =>
            !string.IsNullOrEmpty(item?.PageUrl) && _favoriteUrls.Contains(item.PageUrl);

        private bool ToggleFavorite(TrainhItem item)
        {
            if (string.IsNullOrEmpty(item?.PageUrl)) return false;
            if (_favoriteUrls.Contains(item.PageUrl))
            {
                _favoriteUrls.Remove(item.PageUrl);
                _favorites.RemoveAll(f => string.Equals(f.PageUrl, item.PageUrl, StringComparison.OrdinalIgnoreCase));
                SaveFavorites(_favorites);
                return false;
            }

            _favoriteUrls.Add(item.PageUrl);
            _favorites.Insert(0, new CachedItem
            {
                Name = item.Name,
                Category = item.Category,
                PageUrl = item.PageUrl,
                ThumbnailUrl = item.ThumbnailUrl
            });
            SaveFavorites(_favorites);
            return true;
        }

        private async Task ShowFavoritesAsync()
        {
            if (_favorites.Count == 0)
            {
                MessageBox.Show("Chưa có tranh yêu thích nào.\nHãy bấm dấu ☆ trên tranh để lưu vào yêu thích.",
                    "Yêu thích", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _searchCts?.Cancel();
            _thumbCts?.Cancel();
            ClearCards();
            _allSearchItems = _favorites.Select(f => new TrainhItem
            {
                Name = f.Name,
                Category = string.IsNullOrWhiteSpace(f.Category) ? "Yêu thích" : f.Category,
                PageUrl = f.PageUrl,
                ThumbnailUrl = f.ThumbnailUrl
            }).ToList();

            PopulateCategoryFilter();
            await ApplyCategoryFilterAsync(resetLimit: true);
            if (!IsDisposed)
                SetStatus($"★ Đang hiển thị {_allSearchItems.Count} tranh yêu thích", false);
        }

        // ─── Dọn cache & Lưu kích thước cửa sổ ───────────────────────────────
        private void ClearDiskCacheWithConfirm()
        {
            long bytes = GetDirSize(CacheDir) + GetDirSize(ThumbCacheDir);
            double mb = bytes / (1024.0 * 1024.0);
            var res = MessageBox.Show(
                $"Dung lượng cache hiện tại: {mb:F2} MB.\nBạn có muốn xóa toàn bộ cache tìm kiếm và thumbnail không?",
                "Dọn cache", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (res != DialogResult.Yes) return;

            DeleteFilesInDir(CacheDir);
            DeleteFilesInDir(ThumbCacheDir);
            SetStatus("✔ Đã dọn sạch cache.", false);
        }

        private static long GetDirSize(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return 0;
                return Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                    .Sum(f => new FileInfo(f).Length);
            }
            catch { return 0; }
        }

        private static void DeleteFilesInDir(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }

        private void SaveWindowState()
        {
            _settings.IsMaximized = this.WindowState == FormWindowState.Maximized;
            var bounds = this.WindowState == FormWindowState.Normal ? this.Bounds : this.RestoreBounds;
            if (bounds.Width >= 400 && bounds.Height >= 300)
            {
                _settings.WindowWidth = bounds.Width;
                _settings.WindowHeight = bounds.Height;
            }
            SaveSettings(_settings);
        }

        // ─── Core download logic ──────────────────────────────────────────────
        private async Task<(byte[] Bytes, string Url)> DownloadBestImageBytesAsync(TrainhItem item, CancellationToken ct = default)
        {
            string imgUrl = await GetFullResImageUrl(item, ct).ConfigureAwait(false) ?? item.ThumbnailUrl;
            var bytes = await DownloadImageBytesAsync(imgUrl, item.PageUrl, ct).ConfigureAwait(false);
            if (bytes == null && !string.Equals(imgUrl, item.ThumbnailUrl, StringComparison.OrdinalIgnoreCase))
            {
                imgUrl = item.ThumbnailUrl;
                bytes = await DownloadImageBytesAsync(imgUrl, item.PageUrl, ct).ConfigureAwait(false);
            }
            return (bytes, imgUrl);
        }

        private static readonly HashSet<string> AllowedImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".webp"
        };

        private static readonly HashSet<string> ReservedWindowsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private async Task<string> DownloadItemAsync(TrainhItem item, string folder, CancellationToken ct = default)
        {
            var (bytes, imgUrl) = await DownloadBestImageBytesAsync(item, ct).ConfigureAwait(false);
            if (bytes == null)
                throw new InvalidDataException($"Không tải được ảnh hợp lệ cho \"{item.Name}\"");

            string ext = ".jpg";
            if (Uri.TryCreate(imgUrl, UriKind.Absolute, out var imgUri))
            {
                string rawPath = imgUri.AbsolutePath;
                int slashIdx = rawPath.LastIndexOf('/');
                string filePart = slashIdx >= 0 ? rawPath.Substring(slashIdx + 1) : rawPath;
                int dotIdx = filePart.LastIndexOf('.');
                if (dotIdx >= 0)
                {
                    string candidateExt = filePart.Substring(dotIdx);
                    if (AllowedImageExtensions.Contains(candidateExt))
                        ext = candidateExt.ToLowerInvariant();
                }
            }

            string safeName = Regex.Replace(item.Name ?? "", @"[\x00-\x1F\\/:*?""<>|]", "_").Trim().Trim('.').Trim();
            if (string.IsNullOrEmpty(safeName) || ReservedWindowsNames.Contains(safeName))
                safeName = "tranh";
            if (safeName.Length > 100) safeName = safeName.Substring(0, 100).TrimEnd();

            string path = await Task.Run(() =>
            {
                int i = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    string candidate = i == 0
                        ? Path.Combine(folder, safeName + ext)
                        : Path.Combine(folder, $"{safeName}_{i}{ext}");
                    i++;
                    try
                    {
                        using var fs = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        fs.Write(bytes, 0, bytes.Length);
                        return candidate;
                    }
                    catch (IOException) when (File.Exists(candidate))
                    {
                        // thử tên tiếp theo khi trùng file hoặc tải song song
                    }
                }
            }, ct).ConfigureAwait(false);
            return path;
        }

        // ─── Tải ảnh kèm Referer (tránh bị chặn hotlink), kiểm tra magic bytes ──
        private static async Task<byte[]> DownloadImageBytesAsync(string url, string refererUrl, CancellationToken ct = default)
        {
            if (!IsSafeHttpUrl(url)) return null;
            try
            {
                using var resp = await SendWithRetryAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    if (IsSafeHttpUrl(refererUrl))
                        req.Headers.Referrer = new Uri(refererUrl);
                    return req;
                }, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;
                var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                return IsValidImage(bytes) ? bytes : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsValidImage(byte[] b)
        {
            if (b == null || b.Length < 12) return false;
            if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true; // JPEG
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true; // PNG
            if (b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46) return true; // GIF
            if (b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 &&
                b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return true; // WEBP
            return false;
        }

        // ─── Get full-res URL from item page ──────────────────────────────────
        private async Task<string> GetFullResImageUrl(TrainhItem item, CancellationToken ct = default)
        {
            if (!IsAllowedTomauUrl(item.PageUrl)) return null;
            try
            {
                using var resp = await GetWithRetryAsync(item.PageUrl, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;
                string html = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                // Look for the main content image (og:image or biggest img in content)
                var ogMatch = Regex.Match(html, @"<meta\s+property=""og:image""\s+content=""([^""]+)""", RegexOptions.IgnoreCase);
                if (ogMatch.Success) return ogMatch.Groups[1].Value;

                // fallback: look for full-size image link
                var imgMatch = Regex.Match(html,
                    @"https://tomau\.vn/wp-content/uploads/[^""'\s]+\.(png|jpg|jpeg|webp)",
                    RegexOptions.IgnoreCase);
                if (imgMatch.Success) return imgMatch.Value;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }
            return null;
        }

        // ─── Cache thumbnail ra đĩa (JPEG nén nặng, resize nhỏ để tiết kiệm dung
        // lượng) — %LocalAppData%\ToMauScraper\thumbcache, key theo MD5 của URL ──
        private static string ThumbCacheDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToMauScraper", "thumbcache");

        private static string ThumbCachePath(string url)
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(url));
            string hex = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            return Path.Combine(ThumbCacheDir, hex + ".jpg");
        }

        private static Bitmap LoadThumbFromDiskCache(string url)
        {
            try
            {
                string path = ThumbCachePath(url);
                if (!File.Exists(path)) return null;
                using var fs = File.OpenRead(path);
                using var img = Image.FromStream(fs);
                return new Bitmap(img); // clone để tách khỏi stream trước khi đóng
            }
            catch
            {
                return null;
            }
        }

        private static void SaveThumbToDiskCache(Bitmap bmp, string url)
        {
            try
            {
                Directory.CreateDirectory(ThumbCacheDir);
                var jpegCodec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                    .First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                using var encParams = new System.Drawing.Imaging.EncoderParameters(1);
                using var encParam = new System.Drawing.Imaging.EncoderParameter(
                    System.Drawing.Imaging.Encoder.Quality, 35L); // siêu nén
                encParams.Param[0] = encParam;
                bmp.Save(ThumbCachePath(url), jpegCodec, encParams);
            }
            catch { /* cache lỗi thì bỏ qua */ }
        }

        // Resize nhỏ (tối đa 260px cạnh dài) trước khi nén — vừa đủ hiển thị thumbnail
        private static Bitmap CompressForCache(Image original, int maxDim = 260)
        {
            double scale = Math.Min(1.0, (double)maxDim / Math.Max(original.Width, original.Height));
            int w = Math.Max(1, (int)(original.Width * scale));
            int h = Math.Max(1, (int)(original.Height * scale));

            var resized = new Bitmap(w, h);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(original, 0, 0, w, h);
            }
            return resized;
        }

        // ─── Cài đặt app (thư mục tải về gần nhất, lịch sử tìm kiếm) ───────────
        private static string SettingsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToMauScraper", "settings.json");

        private static AppSettings LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return new AppSettings();
                using var fs = File.OpenRead(SettingsPath);
                var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                var settings = (AppSettings)serializer.ReadObject(fs) ?? new AppSettings();
                settings.RecentSearches ??= new List<string>();
                return settings;
            }
            catch
            {
                return new AppSettings();
            }
        }

        private static void SaveSettings(AppSettings settings)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
                using var fs = File.Create(SettingsPath);
                var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                serializer.WriteObject(fs, settings);
            }
            catch { /* cài đặt lỗi thì bỏ qua, không ảnh hưởng chức năng chính */ }
        }

        private void AddToRecentSearches(string kw)
        {
            _settings.RecentSearches.RemoveAll(s => s.Equals(kw, StringComparison.OrdinalIgnoreCase));
            _settings.RecentSearches.Insert(0, kw);
            if (_settings.RecentSearches.Count > 10)
                _settings.RecentSearches = _settings.RecentSearches.Take(10).ToList();
            SaveSettings(_settings);

            _recentSearchSource.Clear();
            _recentSearchSource.AddRange(_settings.RecentSearches.ToArray());
        }

        // ─── Cache tìm kiếm ra file (JSON, %LocalAppData%\ToMauScraper\cache) ──
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);

        private static string CacheDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToMauScraper", "cache");

        private static string CacheFilePath(string keyword)
        {
            string normalized = keyword.Trim().ToLowerInvariant();
            string safeKey = Regex.Replace(normalized, @"[^a-z0-9À-ỹ]+", "_").Trim('_');
            if (string.IsNullOrEmpty(safeKey)) safeKey = "q";
            if (safeKey.Length > 40) safeKey = safeKey.Substring(0, 40);

            using var md5 = System.Security.Cryptography.MD5.Create();
            byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(normalized));
            string shortHash = BitConverter.ToString(hash, 0, 4).Replace("-", "").ToLowerInvariant();
            return Path.Combine(CacheDir, $"{safeKey}_{shortHash}.json");
        }

        // ─── HTTP Auto-Retry helper cho lỗi mạng tạm thời / 429 / 5xx ─────────
        private static Task<HttpResponseMessage> GetWithRetryAsync(string url, CancellationToken ct = default, int maxRetries = 2)
            => SendWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct, maxRetries);

        private static async Task<HttpResponseMessage> SendWithRetryAsync(
            Func<HttpRequestMessage> requestFactory,
            CancellationToken ct = default,
            int maxRetries = 2)
        {
            int[] backoffMs = { 500, 1500 };
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                HttpResponseMessage resp = null;
                try
                {
                    using var req = requestFactory();
                    resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                    int code = (int)resp.StatusCode;
                    bool transient = code == 429 || code == 500 || code == 502 || code == 503 || code == 504;
                    if (!transient || attempt >= maxRetries)
                        return resp;

                    resp.Dispose();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    resp?.Dispose();
                    throw;
                }
                catch (Exception ex) when ((ex is HttpRequestException || ex is TaskCanceledException) && attempt < maxRetries)
                {
                    resp?.Dispose();
                }

                int delay = backoffMs[Math.Min(attempt, backoffMs.Length - 1)];
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }

        // ─── Duyệt Cache Offline (xem lại các từ khóa đã lưu khi mất mạng) ──────
        private async Task ShowCachedSearchesDialogAsync()
        {
            var entries = ListCachedSearches();
            if (entries.Count == 0)
            {
                MessageBox.Show("Chưa có dữ liệu tìm kiếm nào được lưu trong cache.",
                    "Cache đã lưu", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string selectedPath = null;
            string selectedTitle = null;

            using (var dlg = new Form
            {
                Text = "Cache tìm kiếm đã lưu (Offline)",
                Size = new Size(460, 380),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                Icon = this.Icon
            })
            {
                var listBox = new ListBox
                {
                    Dock = DockStyle.Fill,
                    Font = new Font("Segoe UI", 9.5f),
                    IntegralHeight = false
                };
                foreach (var entry in entries)
                    listBox.Items.Add(entry.Display);
                listBox.SelectedIndex = 0;

                var btnOpen = new Button
                {
                    Text = "Mở bộ tranh này",
                    Dock = DockStyle.Bottom,
                    Height = 36,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.FromArgb(41, 182, 246),
                    ForeColor = Color.White,
                    Font = CardButtonFont,
                    Cursor = Cursors.Hand
                };
                btnOpen.FlatAppearance.BorderSize = 0;

                void AcceptSelection()
                {
                    int idx = listBox.SelectedIndex;
                    if (idx < 0 || idx >= entries.Count) return;
                    selectedPath = entries[idx].Path;
                    selectedTitle = entries[idx].Keyword;
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                }

                btnOpen.Click += (s, e) => AcceptSelection();
                listBox.DoubleClick += (s, e) => AcceptSelection();

                dlg.Controls.Add(listBox);
                dlg.Controls.Add(btnOpen);
                dlg.AcceptButton = btnOpen;

                if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(selectedPath))
                    return;
            }

            var cached = LoadCacheFromFile(selectedPath, ignoreTtl: true);
            if (cached == null || cached.Items == null || cached.Items.Count == 0)
            {
                MessageBox.Show("File cache này bị lỗi hoặc trống.", "Cache", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _searchCts?.Cancel();
            _thumbCts?.Cancel();
            ClearCards();
            _allSearchItems = cached.Items.Select(ci => new TrainhItem
            {
                Name = ci.Name,
                Category = ci.Category,
                PageUrl = ci.PageUrl,
                ThumbnailUrl = ci.ThumbnailUrl
            }).ToList();

            PopulateCategoryFilter();
            await ApplyCategoryFilterAsync(resetLimit: true);
            if (!IsDisposed)
                SetStatus($"📦 (Offline) Đang hiển thị {_allSearchItems.Count} tranh từ cache \"{selectedTitle}\"", false);
        }

        private static List<(string Keyword, string Display, string Path)> ListCachedSearches()
        {
            var list = new List<(string Keyword, string Display, string Path)>();
            try
            {
                if (!Directory.Exists(CacheDir)) return list;
                var files = new DirectoryInfo(CacheDir)
                    .EnumerateFiles("*.json", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(f => f.LastWriteTimeUtc);

                foreach (var f in files)
                {
                    var cached = LoadCacheFromFile(f.FullName, ignoreTtl: true);
                    if (cached == null || cached.Items == null || cached.Items.Count == 0) continue;
                    string kw = !string.IsNullOrWhiteSpace(cached.Keyword)
                        ? cached.Keyword
                        : Path.GetFileNameWithoutExtension(f.Name);
                    string display = $"{kw} — {cached.Items.Count} tranh ({f.LastWriteTime:dd/MM HH:mm})";
                    list.Add((kw, display, f.FullName));
                }
            }
            catch { }
            return list;
        }

        private static CachedResult TryLoadCache(string keyword, bool ignoreTtl = false)
            => LoadCacheFromFile(CacheFilePath(keyword), ignoreTtl);

        private static CachedResult LoadCacheFromFile(string path, bool ignoreTtl)
        {
            try
            {
                if (!File.Exists(path)) return null;
                if (!ignoreTtl && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > CacheTtl) return null;

                using var fs = File.OpenRead(path);
                var serializer = new DataContractJsonSerializer(typeof(CachedResult));
                var result = (CachedResult)serializer.ReadObject(fs);
                return result?.Items != null ? result : null;
            }
            catch
            {
                return null;
            }
        }

        private static void SaveCache(string keyword, List<TrainhItem> items, int categoryCount)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                var data = new CachedResult
                {
                    Keyword = keyword.Trim(),
                    CategoryCount = categoryCount,
                    Items = items.Select(i => new CachedItem
                    {
                        Name = i.Name,
                        Category = i.Category,
                        PageUrl = i.PageUrl,
                        ThumbnailUrl = i.ThumbnailUrl
                    }).ToList()
                };

                using var fs = File.Create(CacheFilePath(keyword));
                var serializer = new DataContractJsonSerializer(typeof(CachedResult));
                serializer.WriteObject(fs, data);
            }
            catch { /* cache lỗi thì bỏ qua, không ảnh hưởng tìm kiếm */ }
        }

        // ─── Helpers ──────────────────────────────────────────────────────────
        private void SetStatus(string msg, bool busy)
        {
            lblStatus.Text = msg;
            progressBar.Visible = busy;
            this.UseWaitCursor = busy;
        }

        private void SafeInvoke(Action action)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) Invoke(action);
                else action();
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private static bool IsSafeHttpUrl(string url, bool httpsOnly = false)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            bool validScheme = httpsOnly
                ? uri.Scheme == Uri.UriSchemeHttps
                : (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
            if (!validScheme || uri.IsLoopback) return false;

            if (IPAddress.TryParse(uri.Host, out var ip))
            {
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                if (IPAddress.IsLoopback(ip)) return false;

                byte[] bytes = ip.GetAddressBytes();
                if (bytes.Length == 4)
                {
                    if (bytes[0] == 10 || bytes[0] == 127 || bytes[0] == 0) return false;
                    if (bytes[0] == 169 && bytes[1] == 254) return false;
                    if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return false;
                    if (bytes[0] == 192 && bytes[1] == 168) return false;
                }
                else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                {
                    if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
                    if ((bytes[0] & 0xFE) == 0xFC) return false; // fc00::/7 unique local
                }
            }
            return true;
        }

        private static bool IsAllowedGithubUrl(string url)
        {
            if (!IsSafeHttpUrl(url, httpsOnly: true)) return false;
            var host = new Uri(url).Host;
            return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAllowedTomauUrl(string url)
        {
            if (!IsSafeHttpUrl(url, httpsOnly: true)) return false;
            var host = new Uri(url).Host;
            return host.Equals("tomau.vn", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".tomau.vn", StringComparison.OrdinalIgnoreCase);
        }

        private static void OpenExternalUrl(string url)
        {
            if (!IsSafeHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch { }
        }

        private static string HtmlDecode(string s)
        {
            return WebUtility.HtmlDecode(s);
        }

        private void SetOperationBusy(bool busy)
        {
            if (IsDisposed || Disposing) return;
            btnSearch.Enabled = !busy;
            btnRefresh.Enabled = !busy;
            btnFavorites.Enabled = !busy;
            lnkCachedOffline.Enabled = !busy;
            cmbCategory.Enabled = !busy;
            btnLoadMore.Enabled = !busy;
            chkSelectAll.Enabled = !busy;
            btnCancel.Visible = busy;
            progressBar.Visible = busy;
            this.UseWaitCursor = busy;
            if (busy)
            {
                btnDownloadAll.Enabled = false;
                btnPrintSelected.Enabled = false;
            }
            else
            {
                btnDownloadAll.Enabled = _filteredItems.Count > 0;
                UpdateSelectionUI();
            }
        }

        private void RefreshBusyState()
        {
            if (IsDisposed || Disposing) return;
            bool stillBusy = _searchCts != null || _thumbCts != null || _downloadCts != null;
            SetOperationBusy(stillBusy);
        }

        private void CancelActiveOperation()
        {
            _searchCts?.Cancel();
            _thumbCts?.Cancel();
            _downloadCts?.Cancel();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && (_searchCts != null || _thumbCts != null || _downloadCts != null))
            {
                CancelActiveOperation();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void ShowOpenFolderLink(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            _lastSavedPath = path;
            if (lnkOpenFolder != null && !IsDisposed)
                lnkOpenFolder.Visible = true;
        }

        private void OpenLastSavedFolder()
        {
            if (string.IsNullOrEmpty(_lastSavedPath)) return;
            try
            {
                string explorer = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                if (File.Exists(_lastSavedPath))
                {
                    Process.Start(new ProcessStartInfo(explorer, $"/select,\"{_lastSavedPath}\"") { UseShellExecute = true });
                }
                else if (Directory.Exists(_lastSavedPath))
                {
                    string dirArg = _lastSavedPath.TrimEnd('\\');
                    if (dirArg.EndsWith(":", StringComparison.Ordinal)) dirArg += "\\";
                    Process.Start(new ProcessStartInfo(explorer, $"\"{dirArg}\"") { UseShellExecute = true });
                }
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _searchCts?.Cancel();
                _thumbCts?.Cancel();
                _downloadCts?.Cancel();
                ClearCards();
                if (components != null) components.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ─── Data model ───────────────────────────────────────────────────────────
    public class TrainhItem
    {
        public string Name { get; set; }
        public string Category { get; set; }
        public string PageUrl { get; set; }
        public string ThumbnailUrl { get; set; }
        public Bitmap Thumbnail { get; set; }
        public bool IsSelected { get; set; }
    }

    // ─── Cài đặt app lưu ra file (JSON) ─────────────────────────────────────────
    [DataContract]
    public class AppSettings
    {
        [DataMember] public string LastDownloadFolder { get; set; }
        [DataMember] public List<string> RecentSearches { get; set; } = new List<string>();
        [DataMember] public int WindowWidth { get; set; }
        [DataMember] public int WindowHeight { get; set; }
        [DataMember] public bool IsMaximized { get; set; }
    }

    // ─── DTO cho cache file (JSON) — không chứa Bitmap ─────────────────────────
    [DataContract]
    public class CachedItem
    {
        [DataMember] public string Name { get; set; }
        [DataMember] public string Category { get; set; }
        [DataMember] public string PageUrl { get; set; }
        [DataMember] public string ThumbnailUrl { get; set; }
    }

    [DataContract]
    public class CachedResult
    {
        [DataMember] public string Keyword { get; set; }
        [DataMember] public int CategoryCount { get; set; }
        [DataMember] public List<CachedItem> Items { get; set; }
    }
}
