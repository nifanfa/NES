using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NES
{
    public class GameRender
    {
        Emulator NES;
        Bitmap textureScreenBuffer;

        byte[] displayBuffer;
        
        public void InitializeGame()
        {
            textureScreenBuffer = new Bitmap(256, 240, PixelFormat.Format32bppArgb);
            displayBuffer = new byte[256 * 240 * 4];
        }

        public void WriteBitmap(byte[] byteToWrite, Color XColor)
        {
            for (int i = 0; i < byteToWrite.Length; i += 4)
            {
                if (byteToWrite[i + 3] == 0)
                {
                    displayBuffer[i] = XColor.B;
                    displayBuffer[i + 1] = XColor.G;
                    displayBuffer[i + 2] = XColor.R;
                    displayBuffer[i + 3] = 0xFF;
                }
                else
                {
                    displayBuffer[i] = byteToWrite[i];
                    displayBuffer[i + 1] = byteToWrite[i + 1];
                    displayBuffer[i + 2] = byteToWrite[i + 2];
                    displayBuffer[i + 3] = byteToWrite[i + 3];
                }
            }

            Rectangle area = new Rectangle(0, 0, 256, 240);
            BitmapData bitmapData = textureScreenBuffer.LockBits(area, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                // Format32bppArgb is tightly packed for this bitmap (stride
                // is 256 * 4), so one native copy avoids 240 interop calls.
                Marshal.Copy(displayBuffer, 0, bitmapData.Scan0, displayBuffer.Length);
            }
            finally
            {
                textureScreenBuffer.UnlockBits(bitmapData);
            }

            NES.Present(textureScreenBuffer);
        }

        public GameRender(Emulator formObject)
        {
            NES = formObject;
            InitializeGame();
        }

        public void DrawPoint(Graphics graphics, int X, int Y, Color color)
        {
            using (SolidBrush brush = new SolidBrush(color))
                graphics.FillRectangle(brush, X, Y, 1, 1);
        }
    }
}
