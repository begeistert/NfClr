# NanoFramework.Clr.Core

Chip-agnostic introspection of a running **.NET nanoFramework** CLR. Walks the in-RAM type system,
managed heap and stack frames — resolving static/instance fields by name, array elements, the method
on a stack frame, and full heap snapshots (used/free bytes + object breakdown) — over a single
abstraction:

```csharp
public interface IClrMemory
{
    uint   ReadWord(uint address);
    ushort ReadHalfWord(uint address);
    byte   ReadByte(uint address);
}
```

The nanoCLR's in-memory layout is identical across the chips it runs on (RP2040, STM32, ESP32, …), so
this knowledge lives here **once**. Each per-chip emulator test kit supplies a thin `IClrMemory`
adapter over its bus; the profiler builds on the same core. That keeps the CLR-walking logic out of
every chip's kit instead of copy-pasted into each.

```
NanoFramework.Clr.Core  ◄── RP2040 test kit (Rp2040ClrMemory)
                        ◄── STM32 test kit  (future)
                        ◄── ESP32 test kit  (future)
                        ◄── NanoFramework.Profiling (future)
```

## License

Business Source License 1.1 (converts to MIT on the Change Date). See `LICENSE-BUSL.txt`.
