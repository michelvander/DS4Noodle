using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DS4Windows
{
    /// <summary>
    /// Sons de liga/desliga do mouse-aim (hotkey Pause/Break). Os WAVs vêm embutidos no
    /// executável e são copiados uma única vez para memória não-gerenciada: PlaySound com
    /// SND_ASYNC lê o buffer depois de retornar, então ele não pode ser movido pelo GC.
    /// </summary>
    static class MouseAimSounds
    {
        private const uint SND_ASYNC = 0x0001;
        private const uint SND_NODEFAULT = 0x0002;
        private const uint SND_MEMORY = 0x0004;

        [DllImport("winmm.dll", SetLastError = false)]
        private static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

        private static readonly Lazy<IntPtr> onSound = new(() => Load("DS4Windows.Sounds.DS4_ON.wav"));
        private static readonly Lazy<IntPtr> offSound = new(() => Load("DS4Windows.Sounds.DS4_OFF.wav"));

        /// <summary>Toca o som correspondente sem bloquear (um novo som interrompe o anterior).</summary>
        public static void Play(bool on)
        {
            if (!Global.MouseAimToggleSound) return; // desligado nas configurações
            try
            {
                IntPtr buf = on ? onSound.Value : offSound.Value;
                if (buf != IntPtr.Zero) PlaySound(buf, IntPtr.Zero, SND_ASYNC | SND_MEMORY | SND_NODEFAULT);
            }
            catch { /* som é opcional: nunca derrubar o toggle */ }
        }

        private static IntPtr Load(string name)
        {
            using Stream s = typeof(MouseAimSounds).Assembly.GetManifestResourceStream(name);
            if (s == null) return IntPtr.Zero;
            byte[] data = new byte[s.Length];
            s.ReadExactly(data);
            IntPtr buf = Marshal.AllocHGlobal(data.Length); // vive até o fim do processo
            Marshal.Copy(data, 0, buf, data.Length);
            return buf;
        }
    }
}
