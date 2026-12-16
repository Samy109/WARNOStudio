namespace WarnoStudio.Core.Models;

public abstract class ProjectEntry
{
    public event Action? EnabledChanged;
    private bool enabled=true;
    public bool Enabled
    {
        get=>enabled;
        set
        {
            if(enabled==value) return;
            enabled=value;
            EnabledChanged?.Invoke();
        }
    }
}
