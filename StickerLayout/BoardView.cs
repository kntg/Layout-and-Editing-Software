using System.Windows;
using System.Windows.Input;

namespace StickerLayout;

// Papan zoom dan geser untuk jendela Rapikan dan editor garis potong. Isi cw × ch (satuan isi) digambar pada skala pas-papan × zoom, dipusatkan
// + geseran: titik layar = (Ox, Oy) + titik isi × Scale. Klik kanan tahan + seret menggeser (klik kiri tetap milik jendela); Ctrl+scroll zoom
// 1x–8x dengan titik di bawah kursor tetap. redraw dipanggil tiap geser atau zoom, dan harus memanggil Fit lagi.
sealed class BoardView
{
    const double Pad = 28; // jarak isi ke tepi papan saat pas-papan, juga margin geseran
    readonly FrameworkElement board;
    readonly Action redraw;
    double zoom = 1, panX, panY;
    Point last; // posisi kursor pada gerakan geser sebelumnya

    public double Scale { get; private set; } = 1;
    public double Ox { get; private set; }
    public double Oy { get; private set; }
    public bool Panning { get; private set; }

    public BoardView(FrameworkElement board, Action redraw)
    {
        (this.board, this.redraw) = (board, redraw);
        board.MouseRightButtonDown += (_, e) => { last = e.GetPosition(board); Panning = board.CaptureMouse(); };
        board.MouseMove += (_, e) =>
        {
            if (!Panning) return;
            var p = e.GetPosition(board);
            Pan(p - last);
            last = p;
        };
        board.MouseRightButtonUp += (_, _) =>
        {
            if (!Panning) return;
            board.ReleaseMouseCapture();
            Panning = false;
        };
        board.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return; // tanpa Ctrl biarkan lewat (scroll panel kiri)
            Zoom(e.GetPosition(board), e.Delta > 0);
            e.Handled = true;
        };
    }

    // Hitung Scale, Ox, Oy untuk isi cw × ch. Geseran dibatasi supaya isi tidak ditarik keluar dari papan: isi yang lebih besar dari papan bisa
    // digeser sampai tepinya berjarak Pad dari tepi papan; isi yang lebih kecil tetap di dekat tengah.
    public void Fit(double cw, double ch)
    {
        double fit = Math.Max(1e-3, Math.Min((board.ActualWidth - 2 * Pad) / cw, (board.ActualHeight - 2 * Pad) / ch));
        Scale = fit * zoom;
        panX = Clamp(panX, cw * Scale, board.ActualWidth);
        panY = Clamp(panY, ch * Scale, board.ActualHeight);
        Ox = (board.ActualWidth - cw * Scale) / 2 + panX;
        Oy = (board.ActualHeight - ch * Scale) / 2 + panY;
    }

    public void Pan(Vector d)
    {
        panX += d.X;
        panY += d.Y;
        redraw();
    }

    // Zoom 1x–8x di atas skala pas-papan; titik isi di bawah at tetap di tempatnya.
    public void Zoom(Point at, bool inward)
    {
        double cx = (at.X - Ox) / Scale, cy = (at.Y - Oy) / Scale;
        zoom = Math.Clamp(zoom * (inward ? 1.1 : 1 / 1.1), 1, 8);
        redraw(); // Scale, Ox, Oy dengan zoom baru dan geseran lama
        panX += at.X - (Ox + cx * Scale);
        panY += at.Y - (Oy + cy * Scale);
        redraw();
    }

    // Geseran maksimum satu sumbu: setengah selisih ukuran isi dan papan, plus margin supaya tepi isi berhenti sebelum tepi papan.
    static double Clamp(double pan, double content, double size)
    {
        double max = Math.Max(0, (content - size) / 2) + Pad;
        return Math.Clamp(pan, -max, max);
    }
}
