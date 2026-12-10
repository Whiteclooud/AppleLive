using System.Collections.ObjectModel;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AppleLive.Presentation.ViewModels;

public sealed partial class FolderNodeViewModel : ObservableObject
{
    public FolderNode Model { get; }
    public ObservableCollection<FolderNodeViewModel> Children { get; } = [];

    [ObservableProperty]
    private bool _isSelected;

    public string Name => Model.Name;
    public string RelativePath => Model.RelativePath;
    public int DirectAssetCount => Model.DirectAssetCount;
    public string DisplayTitle => DirectAssetCount > 0 ? $"{Name} ({DirectAssetCount})" : Name;

    public FolderNodeViewModel(FolderNode model)
    {
        Model = model;
        foreach (var child in model.Children)
        {
            Children.Add(new FolderNodeViewModel(child));
        }
    }
}

public sealed partial class FoldersViewModel : ObservableObject
{
    private readonly ILibraryStore _store;

    public ObservableCollection<FolderNodeViewModel> RootFolders { get; } = [];

    [ObservableProperty]
    private string? _selectedFolderRelativePath;

    [ObservableProperty]
    private string _selectedFolderDisplay = "全部目录";

    public FoldersViewModel(ILibraryStore store)
    {
        _store = store;
    }

    public async Task LoadTreeAsync(LibraryId libraryId, CancellationToken cancellationToken = default)
    {
        var nodes = await _store.GetFolderTreeAsync(libraryId, cancellationToken);
        RootFolders.Clear();
        foreach (var node in nodes)
        {
            RootFolders.Add(new FolderNodeViewModel(node));
        }
    }
}
