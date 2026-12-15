using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using DiscImageStudio.Cd;
using DiscImageStudio.Services;
using Microsoft.Win32;

namespace DiscImageStudio.Wizard;

public partial class WizardWindow : Window
{
    private readonly AppSettings _settings;
    private readonly AppSettingsStore _store;
    private readonly WizardViewModel _viewModel;

    internal WizardWindow(AppSettings settings, AppSettingsStore store, bool demo = false)
    {
        _settings = settings;
        _store = store;
        InitializeComponent();
        _viewModel = demo ? WizardViewModel.CreateDemo(Confirm) : new WizardViewModel(Confirm);
        if (demo) Title = "CD Studio (demostración)";
        DataContext = _viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.RimPoints.CollectionChanged += (_, _) => DrawOverlay();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WizardViewModel.Photo) && _viewModel.Photo is { } photo)
        {
            // One unit of the surface = one pixel of the photo, so a click gives photo pixels directly.
            PhotoSurface.Width = photo.PixelWidth;
            PhotoSurface.Height = photo.PixelHeight;
        }
        if (e.PropertyName is nameof(WizardViewModel.Photo) or nameof(WizardViewModel.RimOutline) or nameof(WizardViewModel.RimIsAuto))
            DrawOverlay();
        if (e.PropertyName is nameof(WizardViewModel.Preview) or nameof(WizardViewModel.CanMoveImage)) DrawImageHandles();
    }

    private Point? _dragFrom;

    /// <summary>While a corner of the picture is dragged: the scale and the distance from its centre at the start.</summary>
    private (double Scale, double Distance)? _resizeFrom;

    private const double HandleSize = 12;

    private void Preview_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.CanMoveImage) return;
        Point at = e.GetPosition(PreviewImage);
        if (HandleAt(at))
        {
            Point centre = ToPreview(_viewModel.ImageCentre);
            _resizeFrom = (_viewModel.Scale, Math.Max(4, (at - centre).Length));
        }
        else
        {
            _dragFrom = at;
        }
        PreviewImage.CaptureMouse();
        e.Handled = true;
    }

    private void Preview_MouseMove(object sender, MouseEventArgs e)
    {
        if (PreviewImage.ActualWidth <= 0) return;
        Point to = e.GetPosition(PreviewImage);
        if (_resizeFrom is { } resize)
        {
            // The corner follows the pointer: the size grows with its distance from the picture's centre.
            double distance = Math.Max(2, (to - ToPreview(_viewModel.ImageCentre)).Length);
            _viewModel.SetImageScale(resize.Scale * distance / resize.Distance);
            return;
        }
        if (_dragFrom is { } from)
        {
            _viewModel.MoveImageBy((to.X - from.X) / PreviewImage.ActualWidth, (to.Y - from.Y) / PreviewImage.ActualHeight);
            _dragFrom = to;
            return;
        }
        if (_viewModel.CanMoveImage) PreviewImage.Cursor = HandleAt(to) ? Cursors.SizeNWSE : Cursors.SizeAll;
    }

    private void Preview_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = null;
        _resizeFrom = null;
        PreviewImage.ReleaseMouseCapture();
    }

    private void Preview_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragFrom = null;
        _resizeFrom = null;
    }

    private void Preview_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_viewModel.CanMoveImage) return;
        _viewModel.ZoomImageBy(e.Delta > 0 ? 1.05 : 1 / 1.05);
        e.Handled = true;
    }

    private Point ToPreview(Point normalized) =>
        new(normalized.X * PreviewImage.ActualWidth, normalized.Y * PreviewImage.ActualHeight);

    private bool HandleAt(Point at) =>
        _viewModel.ImageCorners.Any(c => (ToPreview(c) - at).Length <= HandleSize);

    /// <summary>Outline of the picture with a square on each corner: dragging a corner changes the size.</summary>
    private void DrawImageHandles()
    {
        PreviewOverlay.Children.Clear();
        if (!_viewModel.CanMoveImage || PreviewImage.ActualWidth <= 0) return;
        IReadOnlyList<Point> corners = _viewModel.ImageCorners;
        if (corners.Count != 4) return;
        Polygon outline = new()
        {
            Stroke = Brushes.White,
            StrokeThickness = 1,
            StrokeDashArray = [4, 3],
            Points = new PointCollection(corners.Select(ToPreview)),
        };
        PreviewOverlay.Children.Add(outline);
        foreach (Point corner in corners)
        {
            Point p = ToPreview(corner);
            Rectangle handle = new()
            {
                Width = HandleSize,
                Height = HandleSize,
                Fill = Brushes.White,
                Stroke = new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x33)),
                StrokeThickness = 1,
            };
            Canvas.SetLeft(handle, p.X - (HandleSize / 2));
            Canvas.SetTop(handle, p.Y - (HandleSize / 2));
            PreviewOverlay.Children.Add(handle);
        }
    }

    private void LoadPhoto_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "Foto del disco de prueba",
            Filter = "Fotos|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff|Todos los archivos|*.*",
        };
        if (dialog.ShowDialog(this) == true) _viewModel.LoadPhoto(dialog.FileName);
    }

    private void Photo_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Point point = e.GetPosition(PhotoSurface);
        _viewModel.AddRimPoint(point.X, point.Y);
    }

    private void DrawOverlay()
    {
        PhotoOverlay.Children.Clear();
        if (_viewModel.Photo is not { } photo) return;
        double unit = Math.Max(photo.PixelWidth, photo.PixelHeight) / 520.0;
        if (_viewModel.RimOutline.Count > 1)
        {
            Polyline outline = new()
            {
                Stroke = Brushes.LimeGreen,
                StrokeThickness = 2 * unit,
                Points = new PointCollection(_viewModel.RimOutline.Select(p => new Point(p.X, p.Y))),
            };
            PhotoOverlay.Children.Add(outline);
        }
        // The edge found alone has many points; the green line is enough to check it.
        if (_viewModel.RimIsAuto) return;
        foreach (CdPhotoPoint p in _viewModel.RimPoints)
        {
            double size = 9 * unit;
            Ellipse dot = new() { Width = size, Height = size, Fill = Brushes.OrangeRed, Stroke = Brushes.White, StrokeThickness = unit };
            Canvas.SetLeft(dot, p.X - (size / 2));
            Canvas.SetTop(dot, p.Y - (size / 2));
            PhotoOverlay.Children.Add(dot);
        }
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
