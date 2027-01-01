using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AeroSceneryNG.Core;

namespace AeroSceneryNG.UI
{
    public partial class SettingsWindow : Window
    {
        private readonly MainViewModel viewModel;
        private bool initialized;

        public SettingsWindow(MainViewModel vm)
        {
            InitializeComponent();
            viewModel = vm;

            // 小屏或高缩放下不要把窗口撑出工作区；内容区可滚动。
            Rect workArea = SystemParameters.WorkArea;
            Height = Math.Min(Height, workArea.Height);
            Width = Math.Min(Width, workArea.Width);

            DarkThemeRadio.IsChecked = viewModel.IsDarkTheme;
            LightThemeRadio.IsChecked = !viewModel.IsDarkTheme;
            ChineseRadio.IsChecked = viewModel.Language == Loc.Chinese;
            EnglishRadio.IsChecked = viewModel.Language == Loc.English;

            // 回填搜索引擎设置
            SearchProviderBox.SelectedIndex = viewModel.Settings.SearchProvider;
            AmapKeyBox.Text = viewModel.Settings.AmapApiKey;

            TiandituBox.Text = viewModel.Settings.TiandituKey;
            MapboxBox.Text = viewModel.Settings.MapboxKey;
            SceneryBox.Text = viewModel.Settings.SceneryDirectory;
            FsgBox.Text = viewModel.Settings.FsgDirectory;
            CacheDirBox.Text = viewModel.Settings.CacheDirectory;
            BuildingsFileBox.Text = viewModel.Settings.BuildingsFile ?? "";

            SaveOriginalCheck.IsChecked = viewModel.Settings.SaveOriginalImages;
            OriginalBox.Text = viewModel.Settings.OriginalImagesDirectory;

            initialized = true;

            ProcessingCheck.IsChecked = viewModel.Settings.EnableImageProcessing;
            BrightnessSlider.Value = viewModel.Settings.BrightnessAdjustment;
            ContrastSlider.Value = viewModel.Settings.ContrastAdjustment;
            SaturationSlider.Value = viewModel.Settings.SaturationAdjustment;
            SharpnessSlider.Value = viewModel.Settings.SharpnessAdjustment;
            RedSlider.Value = viewModel.Settings.RedAdjustment;
            GreenSlider.Value = viewModel.Settings.GreenAdjustment;
            BlueSlider.Value = viewModel.Settings.BlueAdjustment;

            WaterCheck.IsChecked = viewModel.Settings.WaterTintEnabled;
            WaterColorBox.Text = viewModel.Settings.WaterTintColor;
            WaterStrengthSlider.Value = viewModel.Settings.WaterTintStrength;

            CacheLimitSlider.Value = viewModel.Settings.CacheLimitMb;
            AutoCleanCheck.IsChecked = viewModel.Settings.AutoCleanCache;
            CacheSizeText.Text = viewModel.CacheSizeText;

            UpdateProcessingState();
            UpdateWaterState();
            UpdateOriginalState();
            UpdateCacheLimitText();

            DarkThemeRadio.Checked += Theme_Checked;
            LightThemeRadio.Checked += Theme_Checked;
            viewModel.PropertyChanged += ViewModel_PropertyChanged;
            Closed += SettingsWindow_Closed;
        }

        private void ViewModel_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if ((string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == "CacheSizeText") && CacheSizeText != null)
            {
                CacheSizeText.Text = viewModel.CacheSizeText;
            }
        }

        private void SettingsWindow_Closed(object sender, EventArgs e)
        {
            viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        }

        private void Theme_Checked(object sender, RoutedEventArgs e)
        {
            if (!initialized) return;
            viewModel.SetTheme(DarkThemeRadio.IsChecked == true);
        }

        /// <summary>Switches the visible settings page from the left navigation.</summary>
        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (!initialized || SettingsScroll == null || PageAppearance == null) return;
            RadioButton radio = sender as RadioButton;
            if (radio == null) return;

            string tag = radio.Tag as string ?? "";
            PageAppearance.Visibility = tag == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
            PageKeys.Visibility = tag == "Keys" ? Visibility.Visible : Visibility.Collapsed;
            PageImage.Visibility = tag == "Image" ? Visibility.Visible : Visibility.Collapsed;
            PageBuildings.Visibility = tag == "Buildings" ? Visibility.Visible : Visibility.Collapsed;
            PageOutput.Visibility = tag == "Output" ? Visibility.Visible : Visibility.Collapsed;
            PageDirs.Visibility = tag == "Dirs" ? Visibility.Visible : Visibility.Collapsed;
            SettingsScroll.ScrollToTop();
            if (tag == "Output") viewModel.RefreshCacheSize();
        }

        private void Language_Checked(object sender, RoutedEventArgs e)
        {
            if (!initialized) return;
            if (ChineseRadio.IsChecked == true) viewModel.SetLanguage(Loc.Chinese);
            else if (EnglishRadio.IsChecked == true) viewModel.SetLanguage(Loc.English);
        }

        private void Processing_Checked(object sender, RoutedEventArgs e)
        {
            UpdateProcessingState();
        }

        private void UpdateProcessingState()
        {
            if (ProcessingPanel != null) ProcessingPanel.IsEnabled = ProcessingCheck.IsChecked == true;
        }

        private void Water_Checked(object sender, RoutedEventArgs e)
        {
            UpdateWaterState();
        }

        private void UpdateWaterState()
        {
            if (WaterPanel != null) WaterPanel.IsEnabled = WaterCheck.IsChecked == true;
        }

        private void Original_Checked(object sender, RoutedEventArgs e)
        {
            UpdateOriginalState();
        }

        private void UpdateOriginalState()
        {
            if (OriginalPanel != null) OriginalPanel.IsEnabled = SaveOriginalCheck.IsChecked == true;
        }

        private void CacheLimit_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateCacheLimitText();
        }

        private void UpdateCacheLimitText()
        {
            if (CacheLimitValue == null) return;
            int mb = (int)CacheLimitSlider.Value;
            CacheLimitValue.Text = mb <= 0 ? Loc.T("不限制") : mb + " MB";
        }

        private void Tuning_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!initialized) return;
            int b = (int)BrightnessSlider.Value;
            int c = (int)ContrastSlider.Value;
            int s = (int)SaturationSlider.Value;
            int sh = (int)SharpnessSlider.Value;
            int r = (int)RedSlider.Value;
            int g = (int)GreenSlider.Value;
            int bl = (int)BlueSlider.Value;

            BrightnessValue.Text = b.ToString();
            ContrastValue.Text = c.ToString();
            SaturationValue.Text = s.ToString();
            SharpnessValue.Text = sh.ToString();
            RgbValue.Text = string.Format("{0} / {1} / {2}", r, g, bl);

            if (WaterStrengthValue != null)
            {
                int w = (int)WaterStrengthSlider.Value;
                WaterStrengthValue.Text = w + "%";
            }
        }

        private void BrowseOriginal_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("选择原图输出目录") };
            if (dialog.ShowDialog() == true) OriginalBox.Text = dialog.FolderName;
        }

        private void BrowseCache_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("选择瓦片缓存目录") };
            if (dialog.ShowDialog() == true) CacheDirBox.Text = dialog.FolderName;
        }

        private void BrowseBuildings_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = Loc.T("选择建筑轮廓文件"),
                Filter = "建筑轮廓 JSON / OSM PBF (*.json;*.osm.pbf)|*.json;*.osm.pbf|All files (*.*)|*.*"
            };
            if (dialog.ShowDialog() == true) BuildingsFileBox.Text = dialog.FileName;
        }

        private async void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            if (button != null) button.IsEnabled = false;
            try
            {
                await viewModel.ClearCacheAsync();
            }
            finally
            {
                if (button != null) button.IsEnabled = true;
                CacheSizeText.Text = viewModel.CacheSizeText;
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var s = viewModel.Settings;

            // === 保存搜索设置 ===
            s.SearchProvider = SearchProviderBox.SelectedIndex;
            s.AmapApiKey = AmapKeyBox.Text.Trim();

            s.EnableImageProcessing = ProcessingCheck.IsChecked == true;
            s.BrightnessAdjustment = (int)BrightnessSlider.Value;
            s.ContrastAdjustment = (int)ContrastSlider.Value;
            s.SaturationAdjustment = (int)SaturationSlider.Value;
            s.SharpnessAdjustment = (int)SharpnessSlider.Value;
            s.RedAdjustment = (int)RedSlider.Value;
            s.GreenAdjustment = (int)GreenSlider.Value;
            s.BlueAdjustment = (int)BlueSlider.Value;

            s.WaterTintEnabled = WaterCheck.IsChecked == true;
            s.WaterTintColor = WaterColorBox.Text.Trim();
            s.WaterTintStrength = (int)WaterStrengthSlider.Value;

            s.TiandituKey = TiandituBox.Text.Trim();
            s.MapboxKey = MapboxBox.Text.Trim();
            s.SceneryDirectory = SceneryBox.Text.Trim();
            s.FsgDirectory = FsgBox.Text.Trim();
            s.CacheDirectory = CacheDirBox.Text.Trim();
            s.BuildingsFile = BuildingsFileBox.Text.Trim();
            s.CacheLimitMb = (int)CacheLimitSlider.Value;
            s.AutoCleanCache = AutoCleanCheck.IsChecked == true;
            s.SaveOriginalImages = SaveOriginalCheck.IsChecked == true;
            s.OriginalImagesDirectory = OriginalBox.Text.Trim();

            // Route the folder change through the view model so the cache instance and its size
            // display switch to the new folder immediately instead of after a restart.
            viewModel.CacheDirectory = s.CacheDirectory;
            viewModel.SaveSettings();
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }
    }
}
