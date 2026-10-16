namespace Quadrant.Interop;

public static class ComInterop
{
    /// <summary>Wraps a native interface pointer, taking over its reference.</summary>
    public static IComObject<T> Wrap<T>(nint pointer) =>
        ComObject.FromPointer<T>(pointer) ?? throw new InvalidOperationException($"Pointer does not implement {typeof(T).Name}.");

    /// <summary>Returns the native IUnknown pointer behind a wrapper without adding a reference.</summary>
    public static nint Pointer(object comObject) => ComObject.ToComInstanceNoAddRef(comObject);
}
