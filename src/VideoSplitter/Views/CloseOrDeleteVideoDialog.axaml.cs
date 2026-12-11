using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace VideoSplitter.Views;

public enum CloseOrDeleteChoice
{
    Cancel,
    UnloadOnly,
    DeleteFileAndUnload
}

public partial class CloseOrDeleteVideoDialog : Window
{
    public CloseOrDeleteVideoDialog()
        : this(string.Empty)
    {
    }

    public CloseOrDeleteVideoDialog(string videoPath)
    {
        InitializeComponent();

        string fileName = string.IsNullOrWhiteSpace(videoPath)
            ? "la vidéo chargée"
            : $"« {Path.GetFileName(videoPath)} »";

        MessageTextBlock.Text =
            $"Voulez-vous simplement retirer {fileName} de l'application ou également la supprimer définitivement du disque ?";
        FilePathTextBlock.Text = videoPath;
        FilePathTextBlock.IsVisible = !string.IsNullOrWhiteSpace(videoPath);
    }

    private void OnUnloadOnlyClick(object? sender, RoutedEventArgs e)
        => Close(CloseOrDeleteChoice.UnloadOnly);

    private void OnDeleteFileAndUnloadClick(object? sender, RoutedEventArgs e)
        => Close(CloseOrDeleteChoice.DeleteFileAndUnload);

    private void OnCancelClick(object? sender, RoutedEventArgs e)
        => Close(CloseOrDeleteChoice.Cancel);
}
