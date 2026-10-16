namespace Quadrant.Interop;

public static class ComInterop
{
    /// <summary>Wraps a native interface pointer, taking over its reference.</summary>
    public static IComObject<T> Wrap<T>(nint pointer) =>
        ComObject.FromPointer<T>(pointer) ?? throw new InvalidOperationException($"Pointer does not implement {typeof(T).Name}.");

    /// <summary>The <typeparamref name="T"/> interface pointer of a wrapped object, valid while the wrapper is alive.</summary>
    public static nint InterfacePointer<T>(IComObject<T> obj) =>
        ComObject.ToComInstanceOfTypeNoAddRef<T>(obj.Object) is var pointer and not 0 ? pointer : throw new InvalidOperationException($"Object does not implement {typeof(T).Name}.");
}
