using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;

namespace FishDesk
{
    internal static class AssetConverter
    {
        private const int MaxSourceBytes = 64 * 1024 * 1024;

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length != 3 || (args[0] != "model" && args[0] != "preview"))
            {
                Console.Error.WriteLine("Usage: GullAssetConvert <model|preview> <input> <output>");
                return 2;
            }
            try
            {
                var input = new FileInfo(args[1]);
                if (!input.Exists || input.Length < 28 || input.Length > MaxSourceBytes)
                    throw new InvalidDataException("资源文件大小不受支持。");
                if (args[0] == "model")
                    File.WriteAllBytes(args[2], GlbModel.ConvertModel(File.ReadAllBytes(input.FullName)));
                else
                    WritePreview(input.FullName, args[2]);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.GetBaseException().Message);
                return 1;
            }
        }

        private static void WritePreview(string input, string output)
        {
            using (var source = Image.FromFile(input))
            {
                if ((long)source.Width * source.Height > 16L * 1024 * 1024)
                    throw new InvalidDataException("预览图片尺寸过大。");
                double scale = Math.Min(1, 144.0 / Math.Max(source.Width, source.Height));
                int width = Math.Max(1, (int)Math.Round(source.Width * scale));
                int height = Math.Max(1, (int)Math.Round(source.Height * scale));
                using (var image = new Bitmap(width, height, PixelFormat.Format24bppRgb))
                {
                    using (var canvas = Graphics.FromImage(image))
                    {
                        canvas.Clear(Color.White);
                        canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        canvas.DrawImage(source, 0, 0, width, height);
                    }
                    image.Save(output, ImageFormat.Jpeg);
                }
            }
        }
    }
}
