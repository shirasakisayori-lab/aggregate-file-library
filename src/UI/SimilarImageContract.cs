using System.Windows;
using FileLibrary.Core;

namespace FileLibrary.UI;

internal delegate Task<IReadOnlyList<FileWriteResult>?> RecycleSelection(
    Window owner, IReadOnlyList<FileItem> files, bool acrossPages);
