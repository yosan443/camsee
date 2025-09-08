using System.Windows;
using System.Windows.Forms;
using System.IO;

namespace Camsee
{
    public partial class SettingsWindow : Window
    {
        public string RecordingDirectory { get; set; } = "";
        public int MaxFiles { get; set; } = 3;

        public SettingsWindow()
        {
            InitializeComponent();
            LoadCurrentSettings();
        }

        private void LoadCurrentSettings()
        {
            // 現在の設定を読み込み
            var settings = AppSettings.Load();
            RecordingDirectory = settings.RecordingDirectory;
            MaxFiles = settings.MaxFiles;

            // UI に反映
            DirectoryTextBox.Text = RecordingDirectory;
            MaxFilesTextBox.Text = MaxFiles.ToString();
            
            UpdateCurrentSettingsDisplay();
        }

        private void UpdateCurrentSettingsDisplay()
        {
            CurrentSettingsText.Text = 
                $"保存ディレクトリ: {RecordingDirectory}\n" +
                $"最大ファイル数: {MaxFiles}個";
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            using var dialog = new FolderBrowserDialog();
            dialog.Description = "録画ファイルの保存ディレクトリを選択してください";
            dialog.SelectedPath = RecordingDirectory;

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                RecordingDirectory = dialog.SelectedPath;
                DirectoryTextBox.Text = RecordingDirectory;
                UpdateCurrentSettingsDisplay();
            }
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            // 入力値検証
            if (string.IsNullOrWhiteSpace(RecordingDirectory))
            {
                System.Windows.MessageBox.Show("保存ディレクトリを指定してください。", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (!int.TryParse(MaxFilesTextBox.Text, out int maxFiles) || maxFiles < 1 || maxFiles > 100)
            {
                System.Windows.MessageBox.Show("最大ファイル数は1～100の整数で入力してください。", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // ディレクトリの存在確認・作成
            try
            {
                if (!Directory.Exists(RecordingDirectory))
                {
                    Directory.CreateDirectory(RecordingDirectory);
                }

                // 書き込み権限テスト
                var testFile = Path.Combine(RecordingDirectory, "test_write.tmp");
                File.WriteAllText(testFile, "test");
                File.Delete(testFile);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"指定されたディレクトリにアクセスできません: {ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // 設定保存
            MaxFiles = maxFiles;
            var settings = new AppSettings
            {
                RecordingDirectory = RecordingDirectory,
                MaxFiles = MaxFiles
            };

            AppSettings.Save(settings);

            System.Windows.MessageBox.Show("設定を保存しました。", "保存完了", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
