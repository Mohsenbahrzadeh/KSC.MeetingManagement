# راهنمای نصب و راه‌اندازی روی سیستم جدید

این فایل چک‌لیست آماده‌سازی یک سیستم تازه برای توسعه و اجرای کامل KSC.MeetingManagement است. اگر این مخزن را روی سیستم دیگری باز کردید، ابتدا همین فایل و سپس لینک‌های مرجع داخل آن را بخوانید؛ وضعیت واقعی سیستم و نسخه‌های مخزن را بررسی کنید، فقط پیش‌نیازهای نصب‌نشده را نصب کنید، برنامه را build و test کنید و سرویس‌های موردنیاز را راه بیندازید. از نصب دوبارهٔ ابزارهای موجود خودداری کنید.

> **تفکیک مهم:** اجرای برنامهٔ وب/API به PostgreSQL نیاز دارد. تماس زنده به LiveKit و TURN نیاز دارد. ضبط تماس علاوه بر آن‌ها به LiveKit Egress، Redis و فضای پایدار نیاز دارد. رونویسی محلی به FFmpeg و یک مدل Whisper نیاز دارد. این‌ها قابلیت‌ها و سرویس‌های جداگانه‌اند.

## خلاصهٔ پیش‌نیازها

| بخش | لازم برای | نسخه/جزئیات |
|---|---|---|
| Git | دریافت و مدیریت کد | نسخهٔ جاری سیستم‌عامل |
| .NET SDK | build، تست و اجرای API/Web | `10.0.402`؛ نسخهٔ دقیق در `global.json` |
| PostgreSQL Server | اجرای برنامه و ذخیرهٔ داده | PostgreSQL 17 توصیه‌شده؛ پایگاه `ksc_meeting` و کاربر برنامه |
| PostgreSQL client tools | مدیریت و backup/restore | `psql`, `pg_dump`, `pg_restore`؛ نسخهٔ major سازگار با سرور |
| مرورگر جدید | رابط و تماس مرورگری | Chrome، Edge، Firefox یا Safari؛ دسترسی دوربین/میکروفون |
| Docker Engine و Compose | اجرای اختیاری پشتهٔ رسانه | ترجیحاً روی میزبان Linux عمومی؛ فایل compose فعلی نیازمند image tag و تنظیم واقعی است |
| LiveKit Server | سیگنالینگ و اتاق رسانه | روی میزبان در دسترس مرورگر؛ DNS/TLS و پورت‌های رسانه |
| coturn | رلهٔ رسانه برای شبکه‌های محدود | دامنه و گواهی TLS؛ پورت‌های TURN و relay |
| Redis | وابستگی Egress | محلی/loopback روی میزبان رسانه |
| LiveKit Egress | ضبط سمت سرور | دسترسی به Redis و LiveKit؛ خروجی در مسیر پایدار |
| FFmpeg | استخراج صوت از MP4 برای رونویسی | executable باید برای API قابل اجرا باشد؛ مقدار پیش‌فرض `ffmpeg` |
| مدل Whisper محلی | رونویسی فارسی ضبط | فایل GGML چندزبانه؛ دانلود دستی از منبع معتبر و ثبت مجوز/نسخه |
| `age` (اختیاری) | رمزگذاری backup | فقط اگر backup رمزگذاری‌شده با روش مستندشده لازم است |

NuGetها (از جمله EF Core، Npgsql، Whisper.net و کتابخانهٔ LiveKit مرورگر) از فایل‌های پروژه و مخزن restore می‌شوند؛ به نصب دستی جداگانه نیاز ندارند. برنامه برای frontend به Node.js نیاز ندارد. `dotnet-ef` تنها ابزار CLI سراسری موردنیاز برای اعمال migration در راهنمای توسعه است.

## ۱. ابزارهای توسعه

1. Git و .NET SDK `10.0.402` را از منابع رسمی متناسب با سیستم‌عامل نصب کنید.
2. در PowerShell از ریشهٔ مخزن بررسی کنید:

   ```powershell
   git --version
   dotnet --info
   dotnet --list-sdks
   ```

3. restore، build و تست:

   ```powershell
   dotnet restore KSC.MeetingManagement.sln
   dotnet build KSC.MeetingManagement.sln
   dotnet test KSC.MeetingManagement.sln
   ```

4. ابزار EF مطابق نسخهٔ پروژه را نصب کنید (اگر از قبل همین نسخه موجود نیست):

   ```powershell
   dotnet tool install --global dotnet-ef --version 10.0.13
   # اگر نسخهٔ دیگری نصب است:
   dotnet tool update --global dotnet-ef --version 10.0.13
   dotnet ef --version
   ```

## ۲. PostgreSQL و اجرای پایهٔ برنامه

PostgreSQL 17 را به‌صورت سرویس محلی نصب/اجرا کنید یا از یک سرویس PostgreSQL قابل‌دسترسی استفاده کنید. فرمان‌های مدیریتی و نصب سرویس با سیستم‌عامل متفاوت‌اند. یک database و کاربر اختصاصی بسازید؛ نمونه برای `psql` با کاربر مجاز:

```sql
CREATE ROLE ksc_dev LOGIN PASSWORD 'یک-گذرواژه-محلی-قوی';
CREATE DATABASE ksc_meeting OWNER ksc_dev;
```

مقادیر محرمانه را در User Secrets در محیط توسعه نگه دارید، نه در فایل‌های commit‌شده:

```powershell
dotnet user-secrets set "ConnectionStrings:Default" "Host=localhost;Port=5432;Database=ksc_meeting;Username=ksc_dev;Password=جایگزین-کنید" --project src/KSC.MeetingManagement.Api
$key = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
dotnet user-secrets set "Auth:SigningKey" $key --project src/KSC.MeetingManagement.Api
```

اعمال migrationها:

```powershell
dotnet ef database update `
  --project src/KSC.MeetingManagement.Infrastructure `
  --startup-project src/KSC.MeetingManagement.Api
```

`appsettings.Development.json` یک connection string محلی بدون password دارد؛ در صورت استفاده از User Secrets، مقدار کامل امن را در آن override کنید.

اجرای محلی در دو ترمینال از ریشهٔ مخزن:

```powershell
dotnet run --project src/KSC.MeetingManagement.Api --launch-profile http
dotnet run --project src/KSC.MeetingManagement.Web --launch-profile http
```

- API: `http://localhost:5227`
- وب: `http://localhost:5272`
- سلامت زنده: `http://localhost:5227/health/live`
- آمادگی وابستگی‌ها: `http://localhost:5227/health/ready`

در دیتابیس development خالی، seed محلی ممکن است حساب `admin@example.com` با گذرواژهٔ `Admin123456@` و tenant `local` ایجاد کند. فقط برای محیط توسعهٔ محلی/دورریختنی است؛ آن را برای محیط مشترک یا production استفاده نکنید.

برای دسترسی معتبر دوربین/میکروفون از HTTPS استفاده کنید:

```powershell
dotnet dev-certs https --trust
dotnet run --project src/KSC.MeetingManagement.Api --launch-profile https
dotnet run --project src/KSC.MeetingManagement.Web --launch-profile https
```

وب HTTPS در `https://localhost:7231` و API در `https://localhost:7154` است. گواهی توسعه فقط برای همان دستگاه است؛ برای میزبان واقعی باید TLS عمومی معتبر فراهم شود.

## ۳. تماس صوتی/تصویری واقعی

برای تماس واقعی، صرفاً build کردن برنامه کافی نیست. یک میزبان Linux با IP عمومی و دامنه‌های قابل‌دسترسی از مرورگر لازم است. راهنمای اجرایی موجود در `deploy/media/README.md` و فایل‌های compose/config است؛ پشته در این مخزن **روی میزبان واقعی آزموده نشده** و image tagها عمداً باید پیش از اجرا pin شوند.

سرویس‌ها:

- LiveKit Server: ارتباط مرورگر و اتاق‌های زنده.
- coturn: TURN/STUN relay برای شبکه‌هایی که اتصال مستقیم WebRTC ندارند.
- Redis: وابستگی داخلی Egress.
- LiveKit Egress: ضبط سمت سرور به MP4.
- Docker Engine + Docker Compose: برای روش استقرار compose موجود (اختیاری برای توسعهٔ بدون تماس واقعی).

DNS، TLS و Firewall میزبان رسانه را طبق `deploy/media/README.md` آماده کنید. محدودهٔ پورت‌های فعلی فایل LiveKit/coturn:

| پورت | پروتکل | کاربرد |
|---|---|---|
| 443 (یا 7880 پشت TLS proxy) | TCP | اتصال امن WebSocket به LiveKit |
| 7881 | TCP | مسیر جایگزین رسانه |
| 50000–60000 | UDP | رسانهٔ LiveKit |
| 3478 | UDP/TCP | TURN |
| 5349 | TCP/TLS | TURN روی TLS |
| 49152–49999 | UDP | relay پورت‌های coturn |

پورت‌های واقعی باید با فایروال provider، router/NAT و config نهایی هماهنگ شوند؛ این پورت‌ها را بدون تأیید و بررسی امنیتی در سیستم/شبکهٔ سازمانی باز نکنید.

فایل `deploy/media/docker-compose.yml` از متغیرهای image اجباری استفاده می‌کند و tag آماده ندارد. نسخهٔ دقیق LiveKit، Egress، Redis و coturn را با بررسی سازگاری و مجوز انتخاب و pin کنید؛ از `latest` استفاده نکنید. `.env.example`، `scripts/gen-secrets.sh` و `scripts/render-config.sh` را برای پیکربندی ببینید. فایل‌های `*.rendered.*` و `.env` حاوی secret هستند و نباید commit یا برای افراد دیگر ارسال شوند.

تنظیمات محرمانهٔ API را در Secret Manager یا متغیرهای محیطی وارد کنید (نه این فایل):

```text
Media__ServerUrl=wss://media.example.org
Media__ApiKey=<همان کلید LiveKit>
Media__ApiSecret=<secret امن حداقل ۳۲ نویسه>
Media__ApiUrl=http://127.0.0.1:7880   # فقط اگر API از آدرس داخلی متفاوت استفاده می‌کند
Turn__Urls=turn:turn.example.org:3478?transport=udp,turns:turn.example.org:5349?transport=tcp
Turn__Secret=<همان TURN REST secret>
```

`Media__ServerUrl` باید از مرورگر کاربر قابل‌دسترسی باشد؛ آدرس loopback برای مرورگر کلاینت مناسب نیست. LiveKit webhook باید به `https://<API-public-host>/api/v1/media/webhook` دسترسی داشته باشد. آزمون اتصال واقعی، حضور دو کاربر و TURN را مطابق `docs/operations/media-acceptance.md` انجام دهید.

## ۴. ضبط تماس

ضبط سمت سرور به همهٔ موارد زیر نیاز دارد:

1. LiveKit Server و **LiveKit Egress سازگار و در حال اجرا**.
2. Redis قابل‌دسترسی برای Egress.
3. فضای دیسک پایدار و backupشده؛ پوشه باید برای فرایند Egress قابل‌نوشتن باشد.
4. API و Egress باید همان پوشهٔ ضبط را در مسیرهایی که در تنظیمات mount می‌شوند ببینند.
5. تنظیم `Media__RecordingPath` برای مسیر داخل Egress، مثلاً `/recordings`.
6. تنظیم `Media__ServerUrl`، `Media__ApiKey` و `Media__ApiSecret` معتبر.

نام پیش‌فرض خروجی ضبط در تنظیمات فعلی شبیه `ksc-{tenantId}-{meetingId}-{time}.mp4` است. صرف نصب PostgreSQL یا LiveKit، ضبط را فعال نمی‌کند. قبل از استفاده، فضای موردنیاز، دسترسی فایل، سیاست نگهداری، backup و رضایت/اطلاع‌رسانی شرکت‌کنندگان را تعیین کنید. راهنمای compose فعلی فقط رسانه را تعریف می‌کند و compose آمادهٔ API ندارد؛ mount مشترک و مجوزهای نوشتن/خواندن را در استقرار واقعی جداگانه تنظیم کنید.

## ۵. رونویسی محلی ضبط (اختیاری)

رونویسی روی خود API انجام می‌شود و فایل صوتی به سرویس ابری فرستاده نمی‌شود. لازم است:

- ضبط MP4 کامل و در دسترس API باشد؛
- FFmpeg نصب باشد و process API بتواند آن را اجرا کند؛
- مدل محلی Whisper با پشتیبانی زبان فارسی از منبع مورداعتماد دانلود شده باشد؛
- فایل مدل و پوشهٔ ضبط به API mount شوند؛ مدل و ضبط برای API read-only باشند؛
- پوشهٔ خروجی transcript برای API writable و پایدار باشد؛
- فضای کافی RAM/CPU برای مدل انتخاب‌شده فراهم باشد.

تنظیم نمونه:

```text
Media__TranscriptionModelPath=/models/ggml-large-v3-turbo.bin
Media__TranscriptionLanguage=fa
Media__FfmpegPath=ffmpeg
Media__TranscriptionRecordingPath=/recordings
Media__TranscriptionOutputPath=/app/App_Data/transcripts
```

اندازه و مجوز مدل را پیش از دریافت بررسی کنید؛ مدل در زمان اجرای برنامه به‌طور خودکار دریافت نمی‌شود. راهنمای دقیق‌تر و نکات native runtime در `deploy/media/README.md` است.

## ۶. ذخیره‌سازی و backup

- PostgreSQL شامل داده‌ها و metadataهاست.
- پیوست‌ها در file storage محلی زیر `Storage:Root` ذخیره می‌شوند؛ آن مسیر باید پایدار، writable و backupشده باشد.
- ضبط MP4 در مسیر جداگانهٔ Egress ذخیره می‌شود و باید برای retention و backup مدیریت شود.
- متن transcript نیز فایل خروجی محلی دارد.
- راهنمای backup/restore پایگاه و فایل‌ها در `docs/operations/backup-restore.md` است؛ backup را رمزگذاری و restore را روی محیط آزمایشی بررسی کنید.

## ۷. چک نهایی راه‌اندازی

- [ ] سیستم‌عامل و architecture شناسایی شد؛ Git و .NET SDK دقیق `10.0.402` نصب/تأیید شد.
- [ ] `dotnet restore`, `dotnet build` و `dotnet test` موفق شدند.
- [ ] PostgreSQL فعال، database/role ساخته و migrationها اعمال شدند.
- [ ] API/Web محلی اجرا و `/health/live` بررسی شد؛ `/health/ready` برای وابستگی‌های تنظیم‌شده بررسی شد.
- [ ] برای تماس browser، HTTPS و دسترسی واقعی camera/microphone فعال‌اند.
- [ ] برای تماس واقعی، LiveKit و TURN از شبکهٔ کلاینت قابل‌دسترسی و آزموده شدند.
- [ ] برای ضبط، Egress و Redis سالم‌اند و فایل MP4 در مسیر پایدار نوشته می‌شود.
- [ ] برای رونویسی، FFmpeg، مدل محلی و mountهای ضبط/خروجی تأیید شدند.
- [ ] secretها در secret store هستند؛ هیچ secret یا فایل rendered وارد Git نشده است.
- [ ] backup و restore آزمایشی و سیاست retention/رضایت ضبط مرور شدند.

## نکات برای دستیار روی سیستم بعدی

هنگام دریافت این مخزن روی سیستم تازه، این سند را به‌عنوان checklist اجرا در نظر بگیر: ابتدا OS، دسترسی admin، نسخه‌های نصب‌شده، Docker/Compose، PostgreSQL، پورت‌ها و مسیرهای پایدار را بررسی کن؛ سپس کمبودها را از منبع رسمی نصب کن و نتیجهٔ هر مرحله را راستی‌آزمایی کن. برای secretها، دامنه/TLS عمومی، انتخاب image tagهایی که هنوز در پروژه pin نشده‌اند، تغییر فایروال، یا نصب روی سرور عمومی از کاربر اطلاعات/تأیید لازم را بگیر؛ secret واقعی را در این سند یا Git ننویس. سرویس‌های LiveKit، TURN، ضبط و مدل Whisper ممکن است دانلود حجیم یا نیازمند منابع/مجوز جداگانه باشند؛ پیش از دریافت، نسخه، منبع، مجوز و ظرفیت را اعلام و تأیید کن. در پایان build/test، health check و آزمون عملیاتی متناسب با قابلیت‌های درخواستی را انجام بده و هر مورد انجام‌نشده را شفاف گزارش کن.

## مراجع مخزن

- `global.json` — نسخهٔ دقیق SDK.
- `docs/DEVELOPMENT.md` — اجرای محلی API/Web، PostgreSQL، HTTPS و تماس.
- `deploy/media/README.md` — LiveKit، coturn، Redis، Egress، ضبط و رونویسی.
- `deploy/media/docker-compose.yml` — سرویس‌های media (نیازمند image tag و config واقعی).
- `docs/operations/media-acceptance.md` — آزمون تماس واقعی و TURN.
- `docs/operations/backup-restore.md` — پشتیبان‌گیری و بازیابی.
