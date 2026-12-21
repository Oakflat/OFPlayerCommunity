using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OFPlayer_WinUI.Views;

/// <summary>The native dialog returns a path without creating/replacing a StorageFile.</summary>
internal static class MusicToolsSavePicker
{
    internal static string? PickNewFile(string title, string kind, string extension, string suggestedName)
    {
        const int capacity = 32768;
        var buffer = Marshal.AllocCoTaskMem(capacity * 2);
        try
        {
            Marshal.Copy(new char[capacity], 0, buffer, capacity);
            var name = (suggestedName + extension).ToCharArray();
            Marshal.Copy(name, 0, buffer, Math.Min(name.Length, capacity - 1));
            var dialog = new OpenFileName
            {
                StructureSize = Marshal.SizeOf<OpenFileName>(), Owner = PickerHost.MainWindowHandle,
                Filter = $"{kind} (*{extension})\0*{extension}\0\0", File = buffer, MaximumFile = capacity,
                Title = title, DefaultExtension = extension.TrimStart('.'),
                Flags = 0x00080000 | 0x00000800 | 0x00000008 | 0x00010000 | 0x00000004,
            };
            if (GetSaveFileName(ref dialog)) return Marshal.PtrToStringUni(buffer);
            var error = CommDlgExtendedError();
            if (error != 0) throw new Win32Exception((int)error);
            return null;
        }
        finally { Marshal.FreeCoTaskMem(buffer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int StructureSize;
        public IntPtr Owner, Instance;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Filter;
        public IntPtr CustomFilter;
        public int MaximumCustomFilter, FilterIndex;
        public IntPtr File;
        public int MaximumFile;
        public IntPtr FileTitle;
        public int MaximumFileTitle;
        [MarshalAs(UnmanagedType.LPWStr)] public string? InitialDirectory;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Title;
        public int Flags;
        public short FileOffset, FileExtension;
        [MarshalAs(UnmanagedType.LPWStr)] public string? DefaultExtension;
        public IntPtr CustomData, Hook, TemplateName, Reserved;
        public int ReservedValue, FlagsEx;
    }

    [DllImport("comdlg32.dll", EntryPoint = "GetSaveFileNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSaveFileName(ref OpenFileName dialog);
    [DllImport("comdlg32.dll")] private static extern uint CommDlgExtendedError();
}
