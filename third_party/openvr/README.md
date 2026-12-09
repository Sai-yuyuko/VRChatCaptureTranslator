# Valve OpenVR SDK

The bundled files are unmodified from Valve's OpenVR SDK tag `v2.12.14`. Builds use the bundled library and verify its SHA-256 before compilation. The Windows x64 DLL has a valid Authenticode signature from Valve Corp.

| Local file | Upstream file | SHA-256 |
| --- | --- | --- |
| `openvr_api.dll` | [bin/win64/openvr_api.dll](https://raw.githubusercontent.com/ValveSoftware/openvr/v2.12.14/bin/win64/openvr_api.dll) | `E61701F75930B4C47615D17F5901CA62EDF1A948F5EA804D4CBBDC94AD2E6E2E` |
| `openvr_api.cs` | [headers/openvr_api.cs](https://raw.githubusercontent.com/ValveSoftware/openvr/v2.12.14/headers/openvr_api.cs) | `65E77D3880B70FBBFE10A8DF8124CDFD112A40146C8C88A982C73C6D78A9AECE` |
| `LICENSE.txt` | [LICENSE](https://raw.githubusercontent.com/ValveSoftware/openvr/v2.12.14/LICENSE) | `F56FF606104D4EF18E617921A75C73AD73B5A1A1D70C69590C29DE16919E04AD` |

From the repository root, use PowerShell to check the DLL independently.

```powershell
Get-FileHash -Algorithm SHA256 .\third_party\openvr\openvr_api.dll
Get-AuthenticodeSignature .\third_party\openvr\openvr_api.dll
```

When upgrading OpenVR, update the SDK files, their provenance, and the pinned DLL hash in `build.ps1` together. OpenVR is distributed under the [BSD 3-Clause license](LICENSE.txt).
