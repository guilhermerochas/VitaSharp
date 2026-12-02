using VitaSharp.Core.Hle;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Records the HLE calls a guest thread makes while it is inside something being traced (a plugin hook's first calls,
/// <see cref="GuestThread.HleCallRecorder"/>): the function, its arguments before the call and its result after it.
/// </summary>
internal interface IHleCallRecorder
{
    /// <summary>A call of <paramref name="function"/> starts with r0-r3; returns its token for <see cref="Returned"/>, or
    /// a negative value when the call is not recorded.</summary>
    int Enter(HleFunction function, uint r0, uint r1, uint r2, uint r3);

    /// <summary>The call with <paramref name="token"/> returned <paramref name="result"/>.</summary>
    void Returned(int token, uint result);
}
