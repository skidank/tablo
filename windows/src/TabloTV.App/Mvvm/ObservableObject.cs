using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TabloTV.App.Mvvm;

/// <summary>
/// Minimal INotifyPropertyChanged base. Deliberately hand-rolled rather than
/// pulled from an MVVM package: the app needs exactly this and a command type,
/// and every dependency is another thing to ship inside the installer.
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Raise change notifications for derived/computed properties too.</summary>
    protected void OnPropertyChanged(params string[] names)
    {
        foreach (string name in names)
        {
            OnPropertyChanged(name);
        }
    }

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
