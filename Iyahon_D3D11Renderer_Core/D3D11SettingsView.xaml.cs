using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Iyahon_D3D11Renderer_Core;

public partial class D3D11SettingsView : UserControl
{
    private CancellationTokenSource? _oidnDownloadCts;
    private CancellationTokenSource? _poseDownloadCts;

    public D3D11SettingsView()
    {
        InitializeComponent();
    }

    private void PresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string presetName })
        {
            D3D11RendererSettings.Default.ApplyQualityPreset(presetName);
        }
    }

    private void BrowseEnvMap_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "HDRI 環境マップ (360° Equirectangular) を選択",
            Filter = "HDRI / 画像ファイル (*.hdr;*.png;*.jpg;*.jpeg;*.dds;*.bmp;*.tif;*.tiff;*.tga)|*.hdr;*.png;*.jpg;*.jpeg;*.dds;*.bmp;*.tif;*.tiff;*.tga|すべてのファイル (*.*)|*.*",
        };
        if (!string.IsNullOrWhiteSpace(D3D11RendererSettings.Default.EnvironmentMapPath))
        {
            try
            {
                dlg.InitialDirectory = System.IO.Path.GetDirectoryName(D3D11RendererSettings.Default.EnvironmentMapPath);
            }
            catch { }
        }
        if (dlg.ShowDialog() == true)
        {
            D3D11RendererSettings.Default.EnvironmentMapPath = dlg.FileName;
        }
    }

    private void ClearEnvMap_Click(object sender, RoutedEventArgs e)
    {
        D3D11RendererSettings.Default.EnvironmentMapPath = string.Empty;
    }

    private void BrowseMatCap_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Workbench カスタム MatCap 画像を選択",
            Filter = "画像ファイル (*.png;*.jpg;*.jpeg;*.bmp;*.tga;*.tif;*.tiff;*.dds)|*.png;*.jpg;*.jpeg;*.bmp;*.tga;*.tif;*.tiff;*.dds|すべてのファイル (*.*)|*.*",
        };
        if (!string.IsNullOrWhiteSpace(D3D11RendererSettings.Default.WorkbenchMatCapPath))
        {
            try
            {
                dlg.InitialDirectory = System.IO.Path.GetDirectoryName(D3D11RendererSettings.Default.WorkbenchMatCapPath);
            }
            catch { }
        }
        if (dlg.ShowDialog() == true)
        {
            D3D11RendererSettings.Default.WorkbenchMatCapPath = dlg.FileName;
        }
    }

    private void ClearMatCap_Click(object sender, RoutedEventArgs e)
    {
        D3D11RendererSettings.Default.WorkbenchMatCapPath = string.Empty;
    }

    private void BrowseOidnDll_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "OpenImageDenoise.dll (OIDN 2.x) を選択",
            Filter = "DLL ファイル (*.dll)|*.dll|すべてのファイル (*.*)|*.*",
        };
        if (!string.IsNullOrWhiteSpace(D3D11RendererSettings.Default.CyclesOidnDllPath))
        {
            try
            {
                dlg.InitialDirectory = System.IO.Path.GetDirectoryName(D3D11RendererSettings.Default.CyclesOidnDllPath);
            }
            catch { }
        }
        if (dlg.ShowDialog() == true)
        {
            D3D11RendererSettings.Default.CyclesOidnDllPath = dlg.FileName;
        }
    }

    private void ClearOidnDll_Click(object sender, RoutedEventArgs e)
    {
        D3D11RendererSettings.Default.CyclesOidnDllPath = string.Empty;
    }

    private async void DownloadOidn_Click(object sender, RoutedEventArgs e)
    {
        if (_oidnDownloadCts != null) return;

        var cts = new CancellationTokenSource();
        _oidnDownloadCts = cts;

        DownloadOidnButton.IsEnabled = false;
        CancelOidnButton.Visibility = Visibility.Visible;
        OidnDownloadProgress.Visibility = Visibility.Visible;
        OidnDownloadProgress.Value = 0;
        OidnDownloadMessageText.Visibility = Visibility.Visible;
        OidnDownloadMessageText.Text = "OIDN のダウンロードを準備しています...";

        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            OidnDownloadProgress.Value = Math.Clamp(p.Percent, 0, 100);
            OidnDownloadMessageText.Text = p.Message;
        });

        try
        {
            var result = await Cycles.OidnDownloader.DownloadAndInstallAsync(progress, null, cts.Token);
            if (result.Success)
            {
                D3D11RendererSettings.Default.CyclesOidnDllPath = result.InstalledDllPath;
                if (D3D11RendererSettings.Default.CyclesDenoiserMode == Cycles.CyclesDenoiserMode.ATrousSvgf)
                {
                    D3D11RendererSettings.Default.CyclesDenoiserMode = Cycles.CyclesDenoiserMode.OidnAuto;
                }
                D3D11RendererSettings.Default.RefreshOidnStatus();
                OidnDownloadMessageText.Text = $"インストール完了！再起動不要ですぐに使えます ({result.Message})";
            }
            else
            {
                OidnDownloadMessageText.Text = result.Message;
            }
        }
        catch (OperationCanceledException)
        {
            OidnDownloadMessageText.Text = "ダウンロードをキャンセルしました。";
        }
        catch (Exception ex)
        {
            OidnDownloadMessageText.Text = $"ダウンロードエラー: {ex.Message}";
        }
        finally
        {
            DownloadOidnButton.IsEnabled = true;
            CancelOidnButton.Visibility = Visibility.Collapsed;
            OidnDownloadProgress.Visibility = Visibility.Collapsed;
            cts.Dispose();
            if (ReferenceEquals(_oidnDownloadCts, cts))
            {
                _oidnDownloadCts = null;
            }
        }
    }

    private void CancelOidn_Click(object sender, RoutedEventArgs e)
    {
        _oidnDownloadCts?.Cancel();
    }

    private void BrowsePoseModelDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "AI動画ポーズ推定 ONNXモデル保存フォルダを選択",
        };
        if (dlg.ShowDialog() == true)
        {
            D3D11RendererSettings.Default.PoseAiModelDirectory = dlg.FolderName;
        }
    }

    private void ClearPoseModelDir_Click(object sender, RoutedEventArgs e)
    {
        D3D11RendererSettings.Default.PoseAiModelDirectory = string.Empty;
    }

    private async void DownloadPoseBasic_Click(object sender, RoutedEventArgs e)
    {
        await RunPoseModelDownloadAsync(Model3D.Rigging.VideoPose.PoseModelManager.BasicPackIds);
    }

    private async void DownloadPose3D_Click(object sender, RoutedEventArgs e)
    {
        await RunPoseModelDownloadAsync(Model3D.Rigging.VideoPose.PoseModelManager.HighAccuracy3DIds);
    }

    private async System.Threading.Tasks.Task RunPoseModelDownloadAsync(Model3D.Rigging.VideoPose.PoseModelId[] ids)
    {
        if (_poseDownloadCts != null) return;
        var cts = new CancellationTokenSource();
        _poseDownloadCts = cts;

        DownloadPoseBasicButton.IsEnabled = false;
        DownloadPose3DButton.IsEnabled = false;
        CancelPoseDownloadButton.Visibility = Visibility.Visible;
        PoseDownloadProgress.Visibility = Visibility.Visible;
        PoseDownloadProgress.Value = 0;
        PoseDownloadMessageText.Visibility = Visibility.Visible;
        PoseDownloadMessageText.Text = "モデルダウンロードを準備中...";

        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            PoseDownloadProgress.Value = Math.Clamp(p.Percent, 0, 100);
            PoseDownloadMessageText.Text = p.Message;
        });

        try
        {
            var result = await Model3D.Rigging.VideoPose.PoseModelManager.DownloadModelsAsync(ids, progress, null, cts.Token);
            D3D11RendererSettings.Default.RefreshPoseAiStatus();
            PoseDownloadMessageText.Text = result.Message;
        }
        catch (OperationCanceledException)
        {
            PoseDownloadMessageText.Text = "ダウンロードをキャンセルしました。";
        }
        catch (Exception ex)
        {
            PoseDownloadMessageText.Text = $"ダウンロードエラー: {ex.Message}";
        }
        finally
        {
            DownloadPoseBasicButton.IsEnabled = true;
            DownloadPose3DButton.IsEnabled = true;
            CancelPoseDownloadButton.Visibility = Visibility.Collapsed;
            PoseDownloadProgress.Visibility = Visibility.Collapsed;
            cts.Dispose();
            if (ReferenceEquals(_poseDownloadCts, cts))
                _poseDownloadCts = null;
        }
    }

    private void CancelPoseDownload_Click(object sender, RoutedEventArgs e)
    {
        _poseDownloadCts?.Cancel();
    }
}
