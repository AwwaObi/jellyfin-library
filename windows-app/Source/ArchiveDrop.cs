using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Com = System.Runtime.InteropServices.ComTypes;

internal sealed partial class LibraryWindow
{
    private static bool CanImportDrop(IDataObject data)
    {
        return data != null && (data.GetDataPresent(DataFormats.FileDrop) ||
            data.GetDataPresent("FileGroupDescriptorW", false) || data.GetDataPresent("FileGroupDescriptor", false));
    }

    // Explorer owns the data object only for the duration of Drop. Read each indexed
    // stream before the first await, then keep our copy until the normal import ends.
    private sealed class ArchiveDrop : IDisposable
    {
        private readonly List<string> files = new List<string>();
        private readonly string folder = Path.Combine(Path.GetTempPath(), "JellyfinDrop-" + Guid.NewGuid().ToString("N"));
        private readonly byte[] buffer = new byte[131072];
        [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref Com.STGMEDIUM medium);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
        [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr memory);

        private static Com.STGMEDIUM Medium(Com.IDataObject data, string format, int index, Com.TYMED type)
        {
            var request = new Com.FORMATETC {
                cfFormat = unchecked((short)DataFormats.GetFormat(format).Id), dwAspect = Com.DVASPECT.DVASPECT_CONTENT,
                lindex = index, tymed = type
            };
            Com.STGMEDIUM result;
            data.GetData(ref request, out result);
            return result;
        }

        private static bool Accept(string path, bool movies)
        {
            string ext = Path.GetExtension(path);
            return movies ? ServiceConnections.MovieExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
                : SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
        }

        private void Save(string name, long size, Action<Stream> write)
        {
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]) *\.", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new IOException("Invalid file name: " + name);
            if (!Directory.Exists(folder)) {
                Leftovers.Add(folder);
                Directory.CreateDirectory(folder);
            }
            string dest = Path.Combine(folder, name);
            if (File.Exists(dest)) throw new IOException("Duplicate name in selection: " + name + ". Drop each separately.");
            using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                files.Add(dest);
                write(output);
                if (size >= 0 && output.Length != size) throw new IOException("Incomplete file: " + name);
            }
        }

        public string[] Read(IDataObject data, bool movies)
        {
            bool wide = data.GetDataPresent("FileGroupDescriptorW", false);
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + "\\";
            var paths = data.GetDataPresent(DataFormats.FileDrop) ? data.GetData(DataFormats.FileDrop) as string[] : null;
            // Explorer describes ordinary files as streams too. Files that really exist outside the temporary
            // folder are used where they are: nothing is copied here, and a video on the Inbox's drive is linked.
            if (paths != null && paths.Length > 0 && paths.All(path => {
                    try {
                        return (File.Exists(path) || Directory.Exists(path)) &&
                            !Path.GetFullPath(path).StartsWith(temp, StringComparison.OrdinalIgnoreCase);
                    } catch (Exception) { return false; }
                }))
                return paths;
            if (!wide && !data.GetDataPresent("FileGroupDescriptor", false)) {
                if (paths == null) return new string[0];
                // Some archive managers provide short-lived paths instead of streams.
                var result = new List<string>();
                foreach (string path in paths) {
                    if (File.Exists(path) && Accept(path, movies) && Path.GetFullPath(path).StartsWith(temp, StringComparison.OrdinalIgnoreCase)) {
                        using (var input = File.OpenRead(path)) Save(Path.GetFileName(path), input.Length, dest => input.CopyTo(dest));
                        result.Add(files.Last());
                    } else result.Add(path);
                }
                return result.ToArray();
            }
            var source = (Com.IDataObject)data;
            var descriptor = Medium(source, wide ? "FileGroupDescriptorW" : "FileGroupDescriptor", -1, Com.TYMED.TYMED_HGLOBAL);
            try {
                IntPtr handle = descriptor.unionmember;
                ulong capacity = GlobalSize(handle).ToUInt64();
                IntPtr ptr = GlobalLock(handle);
                if (ptr == IntPtr.Zero) throw new IOException("Cannot read ZIP selection.");
                try {
                    if (capacity < 4) throw new InvalidDataException();
                    int count = Marshal.ReadInt32(ptr), stride = wide ? 592 : 332;
                    if (count < 0 || count > 10000 || (ulong)(4 + count * stride) > capacity) throw new InvalidDataException();
                    for (int i = 0; i < count; i++) {
                        IntPtr entry = IntPtr.Add(ptr, 4 + i * stride);
                        int flags = Marshal.ReadInt32(entry);
                        if ((flags & 4) != 0 && (Marshal.ReadInt32(entry,36) & 16) != 0) continue;
                        IntPtr text = IntPtr.Add(entry,72);
                        string raw = wide ? Marshal.PtrToStringUni(text,260) : Marshal.PtrToStringAnsi(text,260);
                        string name = Path.GetFileName(raw.Split('\0')[0]);
                        if (!Accept(name,movies)) continue;
                        long size = (flags & 64) == 0 ? -1 : ((long)Marshal.ReadInt32(entry,64) << 32) | (uint)Marshal.ReadInt32(entry,68);
                        Save(name, size, output => CopyContents(source, i, size, output));
                    }
                } finally { GlobalUnlock(handle); }
            } finally { ReleaseStgMedium(ref descriptor); }
            return files.ToArray();
        }

        private void CopyContents(Com.IDataObject source, int index, long expected, Stream output)
        {
            Com.STGMEDIUM medium;
            try { medium = Medium(source,"FileContents",index,Com.TYMED.TYMED_ISTREAM); }
            catch (COMException) { medium = Medium(source,"FileContents",index,Com.TYMED.TYMED_HGLOBAL); }
            try {
                if (medium.tymed == Com.TYMED.TYMED_ISTREAM) {
                    var stream = (Com.IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                    IntPtr read = Marshal.AllocHGlobal(4);
                    try {
                        while (true) {
                            Marshal.WriteInt32(read,0);
                            stream.Read(buffer,buffer.Length,read);
                            int n = Marshal.ReadInt32(read);
                            if (n == 0) break;
                            if (n < 0 || n > buffer.Length || (expected >= 0 && output.Position + n > expected)) throw new InvalidDataException();
                            output.Write(buffer,0,n);
                        }
                    } finally {
                        Marshal.FreeHGlobal(read);
                        if (Marshal.IsComObject(stream)) Marshal.ReleaseComObject(stream);
                    }
                } else if (medium.tymed == Com.TYMED.TYMED_HGLOBAL) {
                    long length = checked((long)GlobalSize(medium.unionmember).ToUInt64());
                    if (expected > length) throw new InvalidDataException();
                    if (expected >= 0) length = expected;
                    IntPtr ptr = GlobalLock(medium.unionmember);
                    if (ptr == IntPtr.Zero) throw new IOException("Cannot read file data.");
                    try {
                        while (length > 0) {
                            int n = (int)Math.Min(buffer.Length,length);
                            Marshal.Copy(ptr,buffer,0,n);
                            output.Write(buffer,0,n);
                            ptr = IntPtr.Add(ptr,n);
                            length -= n;
                        }
                    } finally { GlobalUnlock(medium.unionmember); }
                } else throw new IOException("Unsupported drag format.");
            } finally { ReleaseStgMedium(ref medium); }
        }

        public void Dispose()
        {
            foreach (string path in files) try { File.Delete(path); } catch (IOException) {} catch (UnauthorizedAccessException) {}
            try { Directory.Delete(folder); } catch (IOException) {} catch (UnauthorizedAccessException) {}
            if (!Directory.Exists(folder)) Leftovers.Done(folder);
        }
    }
}
