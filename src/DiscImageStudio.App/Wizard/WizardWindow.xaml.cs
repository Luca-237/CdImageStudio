using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DiscImageStudio.Services;
using Microsoft.Win32;

namespace DiscImageStudio.Wizard;

public partial class WizardWindow : Window
{
    private readonly AppSettings _settings;
    private readonly AppSettingsStore _store;
    private readonly WizardViewModel _viewModel;

    internal WizardWindow(AppSettings settings, AppSettingsStore store)
    {
        _settings = settings;
        _store = store;
        InitializeComponent();
        _viewModel = new WizardViewModel(Confirm);
        DataContext = _viewModel;
    }

    private bool Confirm(string title, string message) =>
        MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            == MessageBoxResult.Yes;

    internal void ReportUnhandledFault(Exception exception) =>
        _viewModel.StatusText = "Error inesperado: " + exception.Message;

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        OpenFolderDialog dialog = new() { Title = "Carpeta con la música o los archivos del disco" };
        if (dialog.ShowDialog(this) == true) _viewModel.SetDataFolder(dialog.FolderName);
    }

    private void ChooseImage_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "Imagen para la cara grabada",
            Filter = "Imágenes|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|Todos los archivos|*.*",
        };
        if (dialog.ShowDialog(this) == true) _viewModel.SetImage(dialog.FileName);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (PickExportFolder("Carpeta donde guardar el archivo para grabar") is string folder)
        {
            await _viewModel.ExportAsync(folder);
            OfferGuide();
        }
    }

    private async void ExportCalibration_Click(object sender, RoutedEventArgs e)
    {
        if (PickExportFolder("Carpeta donde guardar el disco de calibración") is string folder)
        {
            await _viewModel.ExportCalibrationAsync(folder);
            OfferGuide();
        }
    }

    private string? PickExportFolder(string title)
    {
        OpenFolderDialog dialog = new() { Title = title };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private void OfferGuide()
    {
        if (_viewModel.LastGuidePath is string guide && File.Exists(guide))
            ShowGuide(WizardBurnGuide.Title(_viewModel.ExportKind), File.ReadAllText(guide));
    }

    private void ShowGuide_Click(object sender, RoutedEventArgs e) =>
        ShowGuide(WizardBurnGuide.Title(_viewModel.ExportKind), WizardBurnGuide.Text(_viewModel.ExportKind));

    private void ShowGuide(string title, string text)
    {
        TextBox body = new()
        {
            Text = text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            Padding = new Thickness(12),
            BorderThickness = new Thickness(0),
        };
        Window window = new()
        {
            Title = title,
            Owner = this,
            Width = 780,
            Height = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = body,
        };
        window.Show();
    }

    private void OpenAdvanced_Click(object sender, RoutedEventArgs e)
    {
        MainWindow advanced = new(_settings, _store);
        advanced.Show();
    }
}
