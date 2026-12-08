# 03 — Lưu trữ dữ liệu và quản lý profile

## 1. Mô hình dữ liệu

Toàn bộ metadata nằm trong một file JSON duy nhất; dữ liệu trình duyệt nằm trong thư mục riêng cho từng profile.

```
<AppBaseDirectory>/
├── Data/
│   ├── litelogin_db.json           # AppDatabase
│   ├── litelogin_db.json.tmp       # ghi tạm
│   ├── litelogin_db.json.corrupt.<timestamp>.bak
│   └── Profiles/
│       └── <safeProfileId>/        # chính là --user-data-dir của Chromium
│           ├── Local State
│           ├── Default/
│           │   ├── Preferences
│           │   ├── Network/Cookies
│           │   ├── Local Storage/
│           │   └── ...
│           └── _ll_proxy_auth/     # extension MV3 tạm (nếu dùng direct proxy auth)
```

`AppBaseDirectory` là thư mục chứa `LiteLogin.exe`, trừ khi truyền `customBaseDir` (dùng cho test) (`Services/StorageService.cs:22-33`).

## 2. `AppDatabase` — schema

`Models/AppModels.cs:296-306`:

```csharp
public sealed class AppDatabase
{
    public AppSettings Settings { get; set; } = new();
    public List<ProfileGroup> Groups { get; set; } = [ ... "default" ... ];
    public List<BrowserProfile> Profiles { get; set; } = [];
    public List<SavedProxyItem> SavedProxies { get; set; } = [];
    public List<SharedExtensionItem> SharedExtensions { get; set; } = [];
}
```

### 2.1. `BrowserProfile` — các nhóm trường

`Models/AppModels.cs:173-256`:

| Nhóm | Trường tiêu biểu | Ghi chú |
|---|---|---|
| Định danh | `Id` (10 hex), `ApiId` (int), `DisplayOrder` | `ApiId` để tương thích GenLogin |
| Tổ chức | `Name`, `GroupId`, `Tags`, `Notes` | |
| Engine | `BrowserType` (Chrome/Edge/Custom/FingerprintChromium), `CustomBrowserPath` | |
| Môi trường | `UserAgent`, `WindowWidth/Height`, `Language`, `AutoGeoMatchProxy`, `CustomTimezone` | |
| Hành vi | `StartupUrl`, `RestoreLastSession`, `DisableWebRtcUdpLeak`, `MuteAudio` | |
| Mở rộng | `ExtensionPaths`, `CustomLaunchArgs` | |
| Dấu vân tay | `SpoofFingerprint`, `FingerprintSeed`, `WebGlVendor/Renderer`, `HardwareConcurrency`, `DeviceMemoryGb`, `ScreenWidth/Height` | seed > 0 |
| Proxy | `Proxy`, `ProxyRotationPoolIds`, `ProxyRotationIndex` | rotation round-robin |
| Thời gian | `CreatedAt`, `LastOpenedAt` | |

### 2.2. `ProxyConfig`

`Models/AppModels.cs:28-171` gồm cấu hình kết nối **và** cache kết quả GeoIP:

- `Protocol` (`None/Http/Socks5`), `Host`, `Port`, `Username`, `Password`.
- `LastKnownIp/Country/CountryName/City/Timezone/Lat/Lon/Isp`.
- `IsDatacenterHosting`, `LastLatencyMs`, `LastCheckError`, `LastCheckedAt`.

`IsEnabled` yêu cầu protocol khác `None`, host không rỗng, port hợp lệ (`:48-49`). `HasAuth` chỉ cần một trong user/pass khác rỗng (`:51-52`).

### 2.3. `AppSettings`

`Models/AppModels.cs:283-294`: đường dẫn Chrome/Edge, browser mặc định, URL mặc định, ngôn ngữ, kích thước cửa sổ, số cột tile.

## 3. Load / Save

### 3.1. Load có phục hồi

`StorageService.Load` (`Services/StorageService.cs:75-100`):

```csharp
try { Db = JsonSerializer.Deserialize<AppDatabase>(json, JsonOpts); }
catch {
    File.Copy(ConfigFilePath, $"{ConfigFilePath}.corrupt.{now:yyyyMMddHHmmss}.bak");
    Db = new AppDatabase();
}
```

Điểm tốt: **không xoá dữ liệu hỏng**, luôn giữ bản backup trước khi reset. Điểm yếu: người dùng không được thông báo; app im lặng tạo DB rỗng và có thể ghi đè lên file gốc ở lần `Save` kế tiếp (backup vẫn còn).

### 3.2. Save atomic

`Save` (`:210-222`):

```csharp
NormalizeOrder();
var tmpPath = ConfigFilePath + ".tmp";
File.WriteAllText(tmpPath, JsonSerializer.Serialize(Db, JsonOpts));
File.Move(tmpPath, ConfigFilePath, overwrite: true);
```

`File.Move` trên cùng volume là rename atomic ở mức NTFS, nên tránh được file ghi dở. Tuy nhiên **không có fsync** và **không có backup tự động trước mỗi lần ghi** — nếu process chết giữa `WriteAllText` thì `.tmp` hỏng nhưng file chính vẫn nguyên.

`JsonOpts` dùng `WriteIndented = true` và `UnsafeRelaxedJsonEscaping` (`:10-15`) để tiếng Việt không bị escape `\uXXXX` — dễ đọc nhưng tăng kích thước file.

### 3.3. Chuẩn hoá dữ liệu

`NormalizeOrder` (`:155-192`) chạy **trước mỗi lần Save**, đảm bảo:

- `DisplayOrder` = thứ tự hiện tại.
- `ApiId` duy nhất; nếu thiếu/trùng thì cấp từ `100001`.
- `FingerprintSeed <= 0` → sinh seed xác định từ `Id`.
- Sửa các chuỗi WebGL kiểu Linux/macOS (`"Intel Inc."`, `"Apple"`…) vì không hợp lệ trên Windows (`:183-188`).
- Kẹp `ScreenWidth >= 1280`, `ScreenHeight >= 720`.

### 3.4. Seed dấu vân tay xác định

`ComputeDeterministicSeed` (`:140-153`) dùng FNV-1a 32-bit trên `profileId`:

```csharp
hash = 2166136261;
foreach (char c in id) { hash ^= c; hash *= 16777619; }
return 100_000_000 + (int)(hash % 1_899_999_999u);
```

Nhờ vậy cùng một profile luôn có cùng seed qua các lần chạy và sau khi export/import — rất quan trọng để không “đổi máy” với site.

## 4. Vòng đời profile

### 4.1. Tạo

`AddProfile` (`:224-241`):

1. Kiểm tra quota license (`LicenseGuardService.CurrentLicense.MaxProfiles`) → ném `InvalidOperationException` nếu vượt (`:228-233`).
2. `DisplayOrder = Count + 1`.
3. Thêm vào list.
4. Tạo thư mục `Data/Profiles/<safeId>`.
5. `Save()`.

### 4.2. Id an toàn cho filesystem

`GetProfileDirectory` (`:66-73`) lọc ký tự:

```csharp
var safeId = string.Concat(profileId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
```

Đây là biện pháp chống path traversal cơ bản cho `profileId`. Nếu `safeId` rỗng → ném exception.

### 4.3. Clone

`CloneProfile` (`:243-256`) + `CopyEssentialProfileData` (`:258-296`) chỉ copy những gì cần để giữ phiên đăng nhập:

| Copy | Không copy |
|---|---|
| `Local State` | `Cache`, `Code Cache`, `GPUCache` |
| `Default/Preferences`, `Secure Preferences` | `ShaderCache`, `GrShaderCache` |
| `Default/Cookies`, `Bookmarks` | file `.lock`/`LOCK` |
| `Default/Network`, `Local Storage`, `Session Storage`, `IndexedDB` | toàn bộ cache khác |

Đây là điểm thiết kế tốt: clone nhanh, không phình dung lượng, vẫn giữ cookie/localStorage.

### 4.4. Xoá

`DeleteProfile` (`:316-332`) xoá metadata trước, rồi xoá thư mục nếu `deleteDiskData=true`, bọc `try/catch` để không ném lỗi khi file đang bị lock.

### 4.5. Dọn cache chọn lọc

`CleanProfileCache` (`:334-367`) xoá đúng 15 đường dẫn cache, **không đụng** `Network/Cookies`, `Local Storage`, `IndexedDB`:

```
Cache, Code Cache, GPUCache, ShaderCache, GrShaderCache,
GraphiteDawnCache, Crashpad,
Default/Cache, Default/Code Cache, Default/GPUCache,
Default/DawnWebGPUCache, Default/DawnGraphiteCache,
Default/Service Worker/CacheStorage, Default/Service Worker/ScriptCache
```

Trả về số byte giải phóng. Self-test kiểm tra chính xác điều này: cookie phải còn sau khi dọn cache (`Testing/SelfTestRunner.cs:90-93`).

### 4.6. Reset site data

`ResetProfileSiteData` (`:369-377`) xoá toàn bộ thư mục profile rồi tạo lại — tương đương “factory reset” profile.

## 5. Đo dung lượng

- `GetProfileDiskSize` → `CalculateDirectorySize` duyệt đệ quy (`:379-397`).
- `FormatBytes` hiển thị B/KB/MB/GB (`:399-407`).
- `MainForm.RefreshSettingsDiskInfo` tính tổng dung lượng trên background thread rồi cập nhật label (`Forms/MainForm.cs:1393-1406`).

## 6. Export / Import ZIP

### 6.1. Export

`ExportProfilesZip` (`:414-470`):

- Manifest `litelogin_profiles_export_manifest.json` chứa `Version`, `ExportedAt`, danh sách `Profiles`, `Groups` liên quan.
- Nếu `includeBrowserData=true`, duyệt toàn bộ file trong profile dir, **bỏ qua** cache, `_ll_proxy_auth`, `.lock`, `LOCK` (`:448-464`).
- Entry name dùng `/` để ZIP chuẩn hoá (`:465`).
- Nén `CompressionLevel.SmallestSize`.

### 6.2. Import

`ImportProfilesZip` (`:476-543`):

1. Đọc manifest, deserialize `Profiles` và `Groups`.
2. Với mỗi profile: nếu đã tồn tại và `overwriteExisting=false` → skip; nếu overwrite → xoá bản cũ khỏi list.
3. Tạo thư mục profile.
4. Giải nén các entry có prefix `Profiles/<id>/`.
5. `Save()`.

**Rủi ro cần lưu ý:** đường dẫn đích được tính bằng `Path.Combine(dir, rel)` mà **không kiểm tra `..`** (`:527-532`). Một file ZIP độc hại có entry `Profiles/<id>/../../evil` có thể ghi ra ngoài thư mục profile. Xem thêm `12-rui-ro-va-gioi-han.md`.

## 7. Tương thích dữ liệu

- `Db.Settings.DataDirectory` mặc định rỗng; nếu trỏ tới đường dẫn không tồn tại và có `Data/` local thì tự chuyển về portable (`:44-49`, `:114-123`). Nhờ vậy copy nguyên thư mục app sang máy khác vẫn chạy.
- `EnsureDefaults` tự dò Chrome/Edge và ưu tiên Fingerprint-Chromium nếu chỉ có ≤ 1 profile (`:125-135`).
- Không có migration schema theo version; mọi tương thích được xử lý bằng “best effort” trong `EnsureDefaults` + `NormalizeOrder`.

## 8. Đánh giá

**Mạnh:** atomic write, backup file hỏng, clone chọn lọc, dọn cache an toàn cho cookie, seed xác định, ZIP có manifest.

**Yếu:** một file JSON duy nhất cho mọi profile (với hàng nghìn profile sẽ chậm), không có index, không có khoá file chống hai instance ghi đồng thời (mutex chỉ chống hai instance app, nhưng không chống process khác sửa file), ZIP import thiếu kiểm tra traversal.
