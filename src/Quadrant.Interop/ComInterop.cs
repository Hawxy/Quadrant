namespace Quadrant.Interop;

public static unsafe class ComInterop
{
    /// <summary>Wraps a native interface pointer, taking over its reference.</summary>
    public static IComObject<T> Wrap<T>(nint pointer) =>
        ComObject.FromPointer<T>(pointer) ?? throw new InvalidOperationException($"Pointer does not implement {typeof(T).Name}.");

    /// <summary>The <typeparamref name="T"/> interface pointer of a wrapped object, valid while the wrapper is alive.</summary>
    public static nint InterfacePointer<T>(IComObject<T> obj) =>
        ComObject.ToComInstanceOfTypeNoAddRef<T>(obj.Object) is var pointer and not 0 ? pointer : throw new InvalidOperationException($"Object does not implement {typeof(T).Name}.");

    /// <summary>The <typeparamref name="T"/> interface of a COM object, which its wrapper gets through QueryInterface; null when it has none.</summary>
    public static T? As<T>(object obj) where T : class => obj as T;

    /// <summary>IUnknown::QueryInterface through the vtable, for per-frame code that must not allocate a wrapper.</summary>
    public static DirectN.HRESULT QueryInterface(nint unknown, in Guid iid, out nint result)
    {
        nint pointer;
        fixed (Guid* id = &iid)
        {
            var hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)unknown)[0])(unknown, id, &pointer);
            result = pointer;
            return hr;
        }
    }

    /// <summary>Wraps a native interface pointer that someone else owns, adding a reference for the wrapper.</summary>
    public static IComObject<T> Borrow<T>(nint pointer)
    {
        ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)pointer)[1])(pointer);
        return Wrap<T>(pointer);
    }

    /// <summary>IUnknown::Release through the vtable.</summary>
    public static uint Release(nint unknown) => ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)unknown)[2])(unknown);
}
