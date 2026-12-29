# Changelog

## 2.0.0 - SPT 5.0

- Ported to SPT 5.0 (EFT 1.3.5, IL2CPP, BepInEx 6 / BepInXDX, .NET 10).
- Plugin now loads as a BepInEx 6 `BasePlugin`. Frame updates run on an injected `MonoBehaviour`, because `BasePlugin` is not a Unity component.
- Aim blocking still patches `ToggleAim` and both `SetAim` overloads. Camera zoom still writes `Camera.fieldOfView`.
- Settings live in the Configuration Manager (F1 by default).
