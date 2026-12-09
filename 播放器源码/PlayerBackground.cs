using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace LocalMusic
{
    [DataContract]
    public sealed class BackgroundPreferences
    {
        [DataMember] public string CacheName;
        [DataMember] public string ImageName;
        [DataMember] public double CenterX = .5;
        [DataMember] public double CenterY = .5;
        [DataMember] public double Zoom = 1;
        [DataMember] public double Aspect = 1.5;
        [DataMember] public double Blur = 22;
    }

    internal static class BackgroundPicture
    {
        private const string CachePrefix = "background-";
        public const double MaxBlur = 50;
        public const double MaxZoom = 4;

        public static double Limit(double value, double min, double max, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return fallback;
            return Math.Max(min, Math.Min(max, value));
        }

        public static Rect Selection(BitmapSource image, double aspect, double zoom, Point center)
        {
            aspect = Limit(aspect, .2, 8, 1.5);
            zoom = Limit(zoom, 1, MaxZoom, 1);
            double ratio = aspect * image.PixelHeight / image.PixelWidth;
            double width = Math.Min(1, ratio) / zoom;
            double height = Math.Min(1, 1 / ratio) / zoom;
            double x = Limit(center.X, width * .5, 1 - width * .5, .5);
            double y = Limit(center.Y, height * .5, 1 - height * .5, .5);
            return new Rect(x - width * .5, y - height * .5, width, height);
        }

        public static BitmapSource Crop(BitmapSource image, BackgroundPreferences settings)
        {
            Rect area = Selection(image, settings.Aspect, settings.Zoom, new Point(settings.CenterX, settings.CenterY));
            int x = Math.Min(image.PixelWidth - 1, (int)Math.Round(area.X * image.PixelWidth));
            int y = Math.Min(image.PixelHeight - 1, (int)Math.Round(area.Y * image.PixelHeight));
            int width = Math.Max(1, Math.Min(image.PixelWidth - x, (int)Math.Round(area.Width * image.PixelWidth)));
            int height = Math.Max(1, Math.Min(image.PixelHeight - y, (int)Math.Round(area.Height * image.PixelHeight)));
            var cropped = new CroppedBitmap(image, new Int32Rect(x, y, width, height));
            cropped.Freeze();
            return cropped;
        }

        public static BitmapSource Read(string path)
        {
            const int maxPixels = 2048;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                BitmapFrame frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
                int width = frame.PixelWidth;
                int height = frame.PixelHeight;
                int orientation = ReadOrientation(frame);
                stream.Position = 0;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                if (width >= height && width > maxPixels)
                    image.DecodePixelWidth = maxPixels;
                else if (height > maxPixels)
                    image.DecodePixelHeight = maxPixels;
                image.EndInit();
                image.Freeze();
                Matrix transform = OrientationMatrix(orientation);
                if (transform.IsIdentity)
                    return image;
                var corrected = new TransformedBitmap(image, new MatrixTransform(transform));
                corrected.Freeze();
                return corrected;
            }
        }

        private static int ReadOrientation(BitmapFrame frame)
        {
            try
            {
                var metadata = frame.Metadata as BitmapMetadata;
                if (metadata != null)
                    foreach (string key in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
                    {
                        object value = metadata.GetQuery(key);
                        if (value is ushort)
                            return (ushort)value;
                    }
            }
            catch (NotSupportedException) { }
            catch (ArgumentException) { }
            catch (COMException) { }
            return 1;
        }

        private static Matrix OrientationMatrix(int code)
        {
            switch (code)
            {
                case 2: return new Matrix(-1, 0, 0, 1, 0, 0);
                case 3: return new Matrix(-1, 0, 0, -1, 0, 0);
                case 4: return new Matrix(1, 0, 0, -1, 0, 0);
                case 5: return new Matrix(0, 1, 1, 0, 0, 0);
                case 6: return new Matrix(0, 1, -1, 0, 0, 0);
                case 7: return new Matrix(0, -1, -1, 0, 0, 0);
                case 8: return new Matrix(0, -1, 1, 0, 0, 0);
                default: return Matrix.Identity;
            }
        }

        public static string Store(string directory, BitmapSource image)
        {
            Directory.CreateDirectory(directory);
            string name = CachePrefix + Guid.NewGuid().ToString("N") + ".png";
            string path = Path.Combine(directory, name);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            try
            {
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                    encoder.Save(file);
                return name;
            }
            catch
            {
                DeleteCache(directory, name);
                throw;
            }
        }

        public static BitmapSource OpenCache(string directory, string name)
        {
            string path = CachePath(directory, name);
            if (path != null)
            {
                try { return Read(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (NotSupportedException) { }
                catch (FormatException) { }
                catch (ArgumentException) { }
                catch (COMException) { }
            }
            return null;
        }

        public static void DeleteCache(string directory, string name)
        {
            string path = CachePath(directory, name);
            if (path == null)
                return;
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string CachePath(string directory, string name)
        {
            Guid id;
            if (string.IsNullOrEmpty(name) || !name.StartsWith(CachePrefix, StringComparison.Ordinal) ||
                !name.EndsWith(".png", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.Substring(CachePrefix.Length, name.Length - CachePrefix.Length - 4), "N", out id))
                return null;
            return Path.Combine(directory, name);
        }
    }

    internal sealed class CropSurface : FrameworkElement
    {
        private static readonly Brush Shade = MakeShade();
        private BitmapSource _image;
        private Point _center = new Point(.5, .5);
        private readonly double _aspect;
        private double _zoom = 1;
        private Vector _grabOffset;
        public event Action SelectionChanged;
        public Point Center { get { return _center; } }

        public CropSurface(double aspect)
        {
            _aspect = aspect;
            ClipToBounds = true;
            Focusable = true;
            AutomationProperties.SetName(this, "背景取景框");
        }

        public void SetPicture(BitmapSource image, Point center, double zoom)
        {
            _image = image;
            _zoom = zoom;
            SetCenter(center);
            Cursor = image == null ? Cursors.Arrow : Cursors.SizeAll;
        }

        public void SetZoom(double value)
        {
            _zoom = value;
            SetCenter(_center);
        }

        private void SetCenter(Point desired)
        {
            if (_image != null)
            {
                Rect crop = BackgroundPicture.Selection(_image, _aspect, _zoom, desired);
                _center = new Point(crop.X + crop.Width * .5, crop.Y + crop.Height * .5);
            }
            InvalidateVisual();
            var handler = SelectionChanged;
            if (handler != null)
                handler();
        }

        private Rect ImageBounds()
        {
            double scale = Math.Min(ActualWidth / _image.PixelWidth, ActualHeight / _image.PixelHeight);
            double width = _image.PixelWidth * scale;
            double height = _image.PixelHeight * scale;
            return new Rect((ActualWidth - width) * .5, (ActualHeight - height) * .5, width, height);
        }

        private Rect CropBounds(Rect frame)
        {
            Rect crop = BackgroundPicture.Selection(_image, _aspect, _zoom, _center);
            return new Rect(frame.X + crop.X * frame.Width, frame.Y + crop.Y * frame.Height,
                crop.Width * frame.Width, crop.Height * frame.Height);
        }

        protected override void OnRender(DrawingContext drawing)
        {
            drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            if (_image == null)
                return;
            Rect bounds = ImageBounds();
            Rect crop = CropBounds(bounds);
            drawing.DrawImage(_image, bounds);
            drawing.DrawRectangle(Shade, null, new Rect(bounds.Left, bounds.Top, bounds.Width, Math.Max(0, crop.Top - bounds.Top)));
            drawing.DrawRectangle(Shade, null, new Rect(bounds.Left, crop.Bottom, bounds.Width, Math.Max(0, bounds.Bottom - crop.Bottom)));
            drawing.DrawRectangle(Shade, null, new Rect(bounds.Left, crop.Top, Math.Max(0, crop.Left - bounds.Left), crop.Height));
            drawing.DrawRectangle(Shade, null, new Rect(crop.Right, crop.Top, Math.Max(0, bounds.Right - crop.Right), crop.Height));
            drawing.DrawRectangle(null, new Pen(Brushes.White, IsKeyboardFocused ? 2 : 1.25), crop);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
        {
            if (_image == null)
                return;
            Point mouse = args.GetPosition(this);
            Rect frame = ImageBounds();
            if (!frame.Contains(mouse) || frame.Width <= 0 || frame.Height <= 0)
                return;
            Focus();
            Point normalized = new Point((mouse.X - frame.X) / frame.Width, (mouse.Y - frame.Y) / frame.Height);
            _grabOffset = CropBounds(frame).Contains(mouse) ? _center - normalized : new Vector(0, 0);
            CaptureMouse();
            SetCenter(normalized + _grabOffset);
            args.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs args)
        {
            if (!IsMouseCaptured || _image == null)
                return;
            Rect frame = ImageBounds();
            Point mouse = args.GetPosition(this);
            if (frame.Width > 0 && frame.Height > 0)
                SetCenter(new Point((mouse.X - frame.X) / frame.Width, (mouse.Y - frame.Y) / frame.Height) + _grabOffset);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
        {
            if (IsMouseCaptured)
                ReleaseMouseCapture();
        }

        protected override void OnKeyDown(KeyEventArgs args)
        {
            if (_image == null)
                return;
            double shift = Keyboard.Modifiers == ModifierKeys.Shift ? .04 : .01;
            Point center = _center;
            switch (args.Key)
            {
                case Key.Left: center.X -= shift; break;
                case Key.Right: center.X += shift; break;
                case Key.Up: center.Y -= shift; break;
                case Key.Down: center.Y += shift; break;
                default: return;
            }
            SetCenter(center);
            args.Handled = true;
        }

        private static Brush MakeShade()
        {
            var brush = new SolidColorBrush(Color.FromArgb(151, 0, 0, 0));
            brush.Freeze();
            return brush;
        }
    }

    internal sealed class BackgroundEditor
    {
        private readonly Window _owner;
        private readonly double _aspect;
        private readonly CropSurface _crop;
        private readonly Image _preview = new Image { Stretch = Stretch.UniformToFill };
        private readonly Slider _zoom;
        private readonly Slider _blur;
        private readonly TextBlock _fileName = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _zoomValue = new TextBlock();
        private readonly TextBlock _blurValue = new TextBlock();
        private readonly TextBlock _error = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        private readonly Button _apply;
        public Window View { get; private set; }
        public BitmapSource Picture { get; private set; }
        public BackgroundPreferences Result { get; private set; }

        public BackgroundEditor(Window owner, ResourceDictionary theme, double aspect, BitmapSource picture, BackgroundPreferences previous)
        {
            _owner = owner;
            _aspect = aspect;
            View = new Window
            {
                Owner = owner, Title = "背景设置", Width = 648, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, FontFamily = owner.FontFamily, FontSize = 13
            };
            View.Resources.MergedDictionaries.Add(theme);
            View.SetResourceReference(Control.BackgroundProperty, "Panel");
            View.SetResourceReference(Control.ForegroundProperty, "Text");
            _error.SetResourceReference(TextBlock.ForegroundProperty, "AccentText");
            _fileName.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

            var layout = new StackPanel { Margin = new Thickness(20, 17, 20, 16) };
            var top = new DockPanel { Margin = new Thickness(0, 0, 13, 14) };
            var choose = Button("选择图片…", "PrimaryButton");
            choose.Margin = new Thickness(0, 0, 13, 0);
            choose.Click += delegate { ChoosePicture(); };
            top.Children.Add(choose);
            top.Children.Add(_fileName);
            layout.Children.Add(top);

            var images = new Grid { Margin = new Thickness(0, 0, 0, 13) };
            images.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.2, GridUnitType.Star) });
            images.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(13) });
            images.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _crop = new CropSurface(aspect);
            var cropPanel = PreviewPanel("裁剪", _crop);
            images.Children.Add(cropPanel);
            var previewFrame = new Border
            {
                Width = 180, Height = 180 / BackgroundPicture.Limit(aspect, .2, 8, 1.5),
                Child = _preview, ClipToBounds = true, CornerRadius = new CornerRadius(6)
            };
            var fit = new Viewbox { Stretch = Stretch.Uniform, Child = previewFrame, Margin = new Thickness(7) };
            var previewPanel = PreviewPanel("背景预览", fit);
            Grid.SetColumn(previewPanel, 2);
            images.Children.Add(previewPanel);
            layout.Children.Add(images);

            _zoom = Slider("取景范围", 1, BackgroundPicture.MaxZoom, .05);
            _blur = Slider("虚化程度", 0, BackgroundPicture.MaxBlur, 1);
            layout.Children.Add(ControlRow("取景缩放", _zoom, _zoomValue));
            layout.Children.Add(ControlRow("虚化程度", _blur, _blurValue));
            layout.Children.Add(_error);

            var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
            var remove = Button("移除背景", "FlatButton");
            remove.IsEnabled = picture != null;
            remove.Click += delegate { Result = null; View.DialogResult = true; };
            DockPanel.SetDock(remove, Dock.Left);
            footer.Children.Add(remove);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = Button("取消", "FlatButton");
            cancel.IsCancel = true;
            actions.Children.Add(cancel);
            _apply = Button("应用", "PrimaryButton");
            _apply.Margin = new Thickness(8, 0, 0, 0);
            _apply.IsDefault = true;
            _apply.Click += delegate { Result = Selection(); View.DialogResult = true; };
            actions.Children.Add(_apply);
            footer.Children.Add(actions);
            layout.Children.Add(footer);
            View.Content = layout;

            LoadPicture(picture, previous);
            _crop.SelectionChanged += UpdatePreview;
            _zoom.ValueChanged += delegate { _crop.SetZoom(_zoom.Value); };
            _blur.ValueChanged += delegate { UpdatePreview(); };
        }

        private void ChoosePicture()
        {
            var chooser = new OpenFileDialog
            {
                Title = "选择本机图片",
                Filter = "图片 (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff",
                Multiselect = false, CheckFileExists = true
            };
            if (chooser.ShowDialog(View) != true)
                return;
            try
            {
                var picture = BackgroundPicture.Read(chooser.FileName);
                LoadPicture(picture, new BackgroundPreferences { ImageName = Path.GetFileName(chooser.FileName), Blur = _blur.Value });
                _error.Visibility = Visibility.Collapsed;
            }
            catch (IOException) { ShowPictureError(); }
            catch (UnauthorizedAccessException) { ShowPictureError(); }
            catch (NotSupportedException) { ShowPictureError(); }
            catch (FormatException) { ShowPictureError(); }
            catch (ArgumentException) { ShowPictureError(); }
            catch (COMException) { ShowPictureError(); }
        }

        private void ShowPictureError()
        {
            _error.Text = "无法读取这张图片，请选择其他图片。";
            _error.Visibility = Visibility.Visible;
        }

        private void LoadPicture(BitmapSource picture, BackgroundPreferences previous)
        {
            var settings = previous ?? new BackgroundPreferences();
            Picture = picture;
            _fileName.Text = picture == null ? "尚未选择图片" : settings.ImageName ?? "当前背景";
            _fileName.ToolTip = _fileName.Text;
            _zoom.IsEnabled = _blur.IsEnabled = _apply.IsEnabled = picture != null;
            _zoom.Value = BackgroundPicture.Limit(settings.Zoom, 1, BackgroundPicture.MaxZoom, 1);
            _blur.Value = BackgroundPicture.Limit(settings.Blur, 0, BackgroundPicture.MaxBlur, 22);
            _crop.SetPicture(picture, new Point(settings.CenterX, settings.CenterY), _zoom.Value);
            UpdatePreview();
        }

        private BackgroundPreferences Selection()
        {
            Point center = _crop.Center;
            return new BackgroundPreferences
            {
                ImageName = _fileName.Text, Aspect = _aspect,
                CenterX = center.X, CenterY = center.Y, Zoom = _zoom.Value, Blur = _blur.Value
            };
        }

        private void UpdatePreview()
        {
            _zoomValue.Text = _zoom.Value.ToString("0.00") + "×";
            _blurValue.Text = _blur.Value.ToString("0");
            _preview.Source = Picture == null ? null : BackgroundPicture.Crop(Picture, Selection());
            double blur = _blur.Value * .34;
            _preview.Effect = blur == 0 ? null : new BlurEffect { Radius = blur };
            _preview.Margin = new Thickness(-blur * .55);
        }

        private StackPanel PreviewPanel(string label, FrameworkElement content)
        {
            var title = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6), FontWeight = FontWeights.SemiBold };
            var panel = new StackPanel();
            panel.Children.Add(title);
            var frame = new Border { Height = 220, Child = content, ClipToBounds = true, CornerRadius = new CornerRadius(7) };
            frame.SetResourceReference(Border.BackgroundProperty, "SearchSurface");
            panel.Children.Add(frame);
            if (label == "裁剪")
            {
                var hint = new TextBlock { Text = "拖动取景框，或用方向键移动", FontSize = 11, Margin = new Thickness(0, 6, 0, 0) };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "Quiet");
                panel.Children.Add(hint);
            }
            return panel;
        }

        private Grid ControlRow(string label, Slider slider, TextBlock value)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
            var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(caption);
            Grid.SetColumn(slider, 1);
            row.Children.Add(slider);
            value.VerticalAlignment = VerticalAlignment.Center;
            value.HorizontalAlignment = HorizontalAlignment.Right;
            value.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            return row;
        }

        private Slider Slider(string name, double min, double max, double step)
        {
            var slider = new Slider
            {
                Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 5,
                TickFrequency = step, IsSnapToTickEnabled = true,
                Style = (Style)_owner.FindResource("DarkSlider"), VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(slider, name);
            return slider;
        }

        private Button Button(string label, string style)
        {
            return new Button { Content = label, Style = (Style)_owner.FindResource(style), Padding = new Thickness(13, 0, 13, 0) };
        }
    }
}
