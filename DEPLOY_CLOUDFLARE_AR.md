# نشر احجزلي على Cloudflare

## الفكرة باختصار — ليه المعمارية دي؟

Cloudflare Pages بيستضيف ملفات ثابتة (Static) ودوال خفيفة (Functions) بس،
وما بيشغّلش ASP.NET Core ولا SQLite. فالنشر الصح جزأين:

| الجزء | فين | ليه |
|---|---|---|
| الفرونت (React) | **Cloudflare Pages** | سريع، HTTPS جاهز، دومين سهل |
| الباك إند (.NET 10 + SQLite) | **مضيف حاويات/سيرفر** (Docker) | هو اللي فيه قاعدة البيانات والمنطق |
| الربط بينهم | **Pages Function بروكسي** | الفرونت بينادي `/api` و`/hubs` على نفس دومين Pages، والدالة تمرّرها للباك إند |

الملفات الجاهزة في المشروع:

- `wrangler.toml` — إعداد مشروع Pages (الاسم `ehgezly`).
- `functions/api/[[path]].js` و`functions/hubs/[[path]].js` — بروكسي `/api/*`
  و`/hubs/*` (شامل WebSocket بتاع SignalR) إلى متغير البيئة `BACKEND_ORIGIN`.
- `frontend/public/_redirects` — SPA fallback.
- `frontend/public/_headers` — هيدرز أمان + كاش للأصول.
- `Dockerfile` — صورة الباك إند الإنتاجية (Production، `DemoMode=false`،
  حالة في `/var/lib/ehgezly`، من غير أي سر افتراضي) + Litestream مثبّت
  بإصدار وchecksum محددين للنشر المجاني تحت.
- `deploy/docker-entrypoint.sh` — نقطة تشغيل الحاوية: من غير متغيرات B2
  بيشغّل الـAPI مباشرة (محلي/Fly)، ومعاها بيسترجع القاعدة ومفاتيح Data
  Protection من B2 وينسخ كل تغيير لحظيًا.
- `render.yaml` — Blueprint خطة Render المجانية (من غير قرص مدفوع).

> ⚠️ **تحذير أمني حاسم:** ملف `run.bat` بيشغّل Development + DemoMode، وأزرار
> الدخول التجريبي بتدي PlatformAdmin لأي زائر. **ممنوع تعريض التشغيل ده
> للإنترنت بأي شكل** (لا Tunnel ولا غيره). أي نشر عام لازم `DemoMode=false`
> وبيانات تجريبية فقط وباسوردات قوية غير منشورة. الباك إند نفسه بيرفض
> DemoMode خارج Development وبيرفض التشغيل الإنتاجي من غير `Jwt__Key` قوي
> وأصول CORS صريحة HTTPS — دي حمايات مقصودة، ما تلغيهاش.

---

## (٠) النشر المجاني بالكامل — Render Free + Backblaze B2 + Pages

دي التركيبة اللي اخترتها يا محمد (2026-12-23): **صفر بطاقة، صفر دفع**.

| الجزء | فين | التكلفة |
|---|---|---|
| الفرونت | Cloudflare Pages (`ehgezly.pages.dev`، المشروع اتعمل خلاص) | مجاني |
| الباك إند Docker | Render Free (512MB، فرانكفورت) | مجاني، من غير بطاقة |
| قاعدة SQLite + مفاتيح Data Protection | Backblaze B2 (أول 10GB مجانية، من غير بطاقة) عبر Litestream | مجاني |

إزاي البيانات بتنجو رغم إن قرص Render مؤقت؟ Litestream جوه الحاوية بيبث
تغييرات الـWAL إلى B2 كل ثانية تقريبًا، وكل إقلاع بارد بيسترجع القاعدة
والمفاتيح من B2 قبل ما الـAPI يشتغل. لو الاسترجاع فشل لسبب حقيقي
(مفاتيح غلط/شبكة) الحاوية **بترفض تشتغل** بدل ما تبدأ بقاعدة فاضية وتمسح
النسخة الوحيدة.

### عيوب المجاني بصراحة — اقرأها قبل ما تبدأ

- الباك إند **بينام بعد ~15 دقيقة خمول**، وأول طلب بعده بياخد **حوالي
  دقيقة** على ما يصحى (الموقع على Pages بيفتح فورًا، البيانات بتتأخر).
- أداء متواضع: 512MB وCPU صغير، والدور اللحظي SignalR بينقطع مع النوم
  ويرجع لوحده.
- **مفيش بريد/SMTP أصلًا** (قرار منتج): لا تأكيد إيميل ولا إعادة تعيين
  بالإيميل ولا تذكيرات بريدية، فحجب SMTP الصادر على Render المجاني مش
  مشكلة. استعادة كلمة المرور برابط سري لمرة واحدة يولّده الأدمن من صفحة
  المستخدمين ويُسلّمه يدويًا، والإشعارات داخل المنصة فقط.
- 750 ساعة/شهر و5GB باندويث — تكفي خدمة واحدة للتجربة والإطلاق الأولي.
- ده **مش لبيانات مرضى حقيقية**: يصلح ديمو حي وإطلاق أولي وعرض على عملاء.
  للتشغيل الحقيقي لاحقًا أرخص قفزة Fly/Railway بحوالي 5 دولار (قسم أ).

### الخطوة ١ — حساب Backblaze B2 (من غير بطاقة)

1. اعمل حساب على [backblaze.com](https://www.backblaze.com) وفعّل B2 Cloud Storage.
2. اعمل **Bucket خاص** (Private) باسم زي `ehgezly-backup` — اختر أقرب منطقة
   متاحة وسجّلها (مثلًا `us-west-004`؛ هتظهر في الـEndpoint). وحط
   **Lifecycle Settings** على «Keep only the last version of the file» عشان
   نسخ ملفات Litestream القديمة ما تاكلش الـ10GB المجانية.
3. من **Application Keys** اعمل مفتاح **محدود على الـBucket ده بس**
   بصلاحيات قراءة وكتابة. احفظ `keyID` والـ`applicationKey` — بيظهروا مرة
   واحدة بس، وحطهم في مدير كلمات مرور، **ما تبعتهمش في الشات أبدًا**.
4. الـEndpoint بيبقى على شكل `https://s3.<region>.backblazeb2.com`
   (مثلًا `https://s3.us-west-004.backblazeb2.com`).

### الخطوة ٢ — ارفع المشروع الحالي على GitHub (لازم، وقرار الطريقة ليك)

Render المجاني بينشر من مستودع GitHub، فالمشروع الحالي (بهوية Ondel والقلب
وإصلاحات UX وملفات النشر دي) لازم يترفع الأول — ده **لسه ما اتعملش**،
وطريقته (مباشر على `main` ولا فرع + PR) قرارك. ملحوظة: ملفات البروكسي
الـ`.js` وسكربت `deploy/docker-entrypoint.sh` جهازك رفض مزامنتها قبل كده،
فالرفع لازم يتم من النسخة الكاملة هنا أو تنسخ الملفات دي يدويًا عندك قبل
الرفع من جهازك. من غير الخطوة دي Render مش هيشوف الكود الجديد.

### الخطوة ٣ — حساب Render وإنشاء الخدمة

1. اعمل حساب على [render.com](https://render.com) (من غير بطاقة) واربطه بـGitHub.
2. **New ← Blueprint** واختر مستودع المشروع — هيقرأ `render.yaml` ويعمل
   خدمة `ehgezly-api` على الخطة المجانية. (أو New ← Web Service ← Docker
   يدويًا بنفس الإعدادات.)
3. قبل أول Deploy أو بعده مباشرة، املأ المتغيرات اللي `sync: false` في
   **Environment** بلوحة Render **بس** (ما تتكتبش في أي ملف):
   - `LITESTREAM_BUCKET` اسم الـBucket، `LITESTREAM_ENDPOINT` زي فوق،
     `LITESTREAM_REGION` المنطقة (مثلًا `us-west-004`)،
     `LITESTREAM_ACCESS_KEY_ID` هو الـkeyID،
     `LITESTREAM_SECRET_ACCESS_KEY` هو الـapplicationKey.
   - `Jwt__Key` و`PasswordReset__Key`: ولّدهم عندك محليًا في PowerShell
     والصقهم في Render مباشرة:
     ```powershell
     [Convert]::ToBase64String((1..64 | ForEach-Object { Get-Random -Maximum 256 }))
     ```
     شغّلها مرتين، قيمة مختلفة لكل سر، وما تحفظهمش في ملف بالمشروع.
   - `AllowedHosts` = اسم خدمتك على Render من غير `https://`
     (مثلًا `ehgezly-api.onrender.com` — لو الاسم اتاخد Render هيديك لاحقة،
     خد الاسم الفعلي من لوحته).
4. Deploy واصبر أول بناء (بيبني الفرونت والباك إند وLitestream).
   تحقق: افتح `https://ehgezly-api.onrender.com/api/health/live`
   (باسمك الفعلي) لازم يرجّع 200. أول مرة ممكن ياخد دقيقة على ما يصحى.

### الخطوة ٤ — أول مدير منصة (مرة واحدة بس)

1. في Environment على Render حط `AdminBootstrap__Enabled=true` واملأ
   `EHGEZLY_BOOTSTRAP_ADMIN_EMAIL` و`EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD`
   (باسورد قوي من عندك) و`EHGEZLY_BOOTSTRAP_ADMIN_NAME` و
   `EHGEZLY_BOOTSTRAP_ADMIN_PHONE`، وبعدين Deploy/Restart.
2. سجّل دخول من الموقع بعد ربط Pages (الخطوة ٥) أو من عنوان Render مباشرة.
3. **فورًا بعدها**: رجّع `AdminBootstrap__Enabled=false` وامسح قيم
   `EHGEZLY_BOOTSTRAP_ADMIN_*` الأربعة من Render. ما تسيبهمش.

### الخطوة ٥ — اربط Pages بالباك إند وانشر الفرونت

1. Cloudflare Dashboard ← Workers & Pages ← `ehgezly` ← Settings ←
   Environment variables ← `BACKEND_ORIGIN` =
   `https://ehgezly-api.onrender.com` (اسمك الفعلي، من غير `/` أخيرة)،
   للإنتاج والمعاينة.
2. انشر الفرونت من GitHub (إعدادات البناء في قسم ٢ تحت) أو بـWrangler من
   جهازك. أي تغيير في `BACKEND_ORIGIN` بعده محتاج Redeploy.
3. جرّب على `ehgezly.pages.dev`: الرئيسية، دخول المدير، إنشاء عيادة/طبيب،
   حجز كامل، وتابع الدور.

### الخطوة ٦ — اختبار دورة النوم والاستعادة (مهم، مرة واحدة)

1. اعمل حجز تجريبي وافتكر رقمه.
2. سيب الموقع ~20 دقيقة من غير أي طلب (الباك إند هينام).
3. افتح الموقع تاني: أول تحميل بيانات هياخد حوالي دقيقة، وبعدها **الحجز
   لازم يكون موجود** — ده إثبات إن Litestream/B2 شغالين. لو البيانات
   ضاعت، وقّف ومتكملش؛ راجع متغيرات B2 وسجلات Render.
4. جرّب كمان من الموبايل: حجز + تابع الدور.

> حدود الحل بصراحة: فقدان محتمل لآخر ثوانٍ من الكتابات عند قتل مفاجئ
> للحاوية (النسخ كل ثانية تقريبًا، والإغلاق الطبيعي بيعمل مزامنة أخيرة).
> مفاتيح Data Protection بتتأرشف كل 5 دقائق وعند الإغلاق؛ قتل مفاجئ ممكن
> يضيّع تغيير مفاتيح من آخر 5 دقائق — أثره تسجيل خروج المستخدمين بس،
> مش فقدان بيانات. نسخة كاتبة واحدة فقط (خدمة Render واحدة) — ما تزودش
> عدد النسخ أبدًا مع SQLite.

---

## (أ) النشر الكامل الدائم

> حالة 2026-12-23: مشروع Pages باسم `ehgezly` اتعمل فعلًا على حساب محمد
> (`ehgezly.pages.dev`)، لكن **ما اتنشرش عليه أي ملفات لسه** — النشر بيحصل
> بعد ما الباك إند يبقى شغال و`BACKEND_ORIGIN` يتحط، عشان ما يطلعش موقع مكسور.

### اختيار مضيف الباك إند (مقارنة أسعار رسمية، 2026-12-23)

الشرط الحاسم: قرص دائم لـSQLite + تشغيل دائم عشان SignalR + HTTPS/WebSocket.

| المضيف | أصغر إعداد صالح/شهر | ملحوظة |
|---|---|---|
| **Fly.io** (المرشح الأول) | **$0** ضمن $5 استخدام مجاني شهريًا ببطاقة (512MB ‏~$3.69 + قرص 1GB ‏$0.15) | تجاوز $5 يحوّلك لخطة مدفوعة ويُحسب الشهر كله؛ 512MB ضيقة على .NET ولازم اختبار ذاكرة |
| **Railway Hobby** (الثاني) | **$5–7** (اشتراك $5 يشمل $5 استخدام، والزيادة حسب الذاكرة/CPU الفعلي) | أسهل تشغيلًا؛ فاتورة مش ثابتة، حط حد إنفاق |
| Render Starter | $7.25 (0.5CPU/512MB ‏$7 + قرص 1GB ‏$0.25) | فاتورة ثابتة، فرانكفورت متاحة؛ تحقق من سعر $7 في صفحة الأسعار قبل الشراء |
| Cloudflare Containers | ~$12+ و**مرفوض** | القرص مؤقت وبيتمسح عند النوم — ما ينفعش SQLite |
| Oracle Always Free | $0 و**غير موصى به للإنتاج** | خطر استرداد الـVM الخاملة + إدارة ذاتية كاملة |
| Koyeb | $29 | غالٍ جدًا مقارنة بالباقي |

المصادر: صفحات الأسعار الرسمية لـFly.io وRailway وRender وCloudflare
Containers وKoyeb وتوثيق Oracle Always Free (روابطها في تقرير المقارنة).

**إعدادات جاهزة في المشروع:** `fly.toml` (Fly، Volume على
`/var/lib/ehgezly`، autostop مقفول، فحص صحة) و`railway.toml` (Railway،
Dockerfile + فحص صحة) و`render.yaml` (Render Blueprint **للخطة المجانية**
مع Litestream/B2 — قسم ٠ فوق؛ لو رقيت Render لمدفوع بقرص دائم، شيل
متغيرات B2 وهيشتغل على القرص مباشرة). كلها من غير أسرار؛ القيم السرية
بتتحط في لوحة تحكم المضيف بس.

#### خطوات Fly.io (المرشح الأول)

```powershell
# بعد إنشاء حساب Fly وإضافة بطاقة (لازم للاستخدام المجاني $5)
fly launch --no-deploy --name ehgezly-api --region fra
fly volumes create ehgezly_data --size 1 --region fra
fly secrets set Jwt__Key=<سر> PasswordReset__Key=<سر> AllowedHosts=ehgezly-api.fly.dev Cors__AllowedOrigins__0=https://ehgezly.pages.dev Database__MigrateOnStartup=true
fly deploy --ha=false
```

`--ha=false` مهم: الافتراضي نسختين وده بيضاعف التكلفة وبيكسر SQLite.
تحقق: `https://ehgezly-api.fly.dev/api/health/live` لازم يرجّع 200.
راقب الاستهلاك عشان ما تعديش $5 من غير ما تحس.

#### خطوات Railway (البديل)

1. أنشئ حساب Railway وفعّل Hobby، ومشروع جديد من مستودع GitHub أو
   `railway up` من مجلد المشروع (هيقرأ `railway.toml`).
2. أضف Volume واربطه بـ`/var/lib/ehgezly`.
3. حط متغيرات البيئة من الجدول تحت (الأسماء في `railway.toml`)،
   وحط حد إنفاق شهري.
4. فعّل دومين عام للخدمة؛ عنوانه هو `BACKEND_ORIGIN`.

#### بعد ما الباك إند يشتغل — ربط Pages وإعادة النشر

1. Cloudflare Dashboard ← Workers & Pages ← `ehgezly` ← Settings ←
   Environment variables ← `BACKEND_ORIGIN` = عنوان الباك إند HTTPS
   (من غير `/` أخيرة)، للإنتاج والمعاينة.
2. انشر الفرونت: من GitHub (Build command وOutput زي قسم 2 تحت) أو
   بـWrangler من جهازك. أي تغيير في `BACKEND_ORIGIN` بعده محتاج
   إعادة نشر (Redeploy) عشان الدوال تقرأ القيمة الجديدة.
3. جرّب على `ehgezly.pages.dev`: الرئيسية، دخول، حجز، تابع الدور.

> ملحوظة GitHub: النشر التلقائي من GitHub (Pages أو Railway) محتاج رفع
> المشروع الحالي للمستودع أولًا — ده لسه ما اتعملش، وطريقته (مباشر على
> main ولا فرع/PR) قرار محمد. البديل من غير GitHub: Wrangler للفرونت
> و`fly deploy`/`railway up` للباك إند من جهازه.

### 1) انشر الباك إند الأول (Docker على مضيف حاويات)

أي مضيف بيشغّل حاويات ويديك HTTPS + Volume دائم ينفع (VPS بـDocker، أو
خدمة حاويات مُدارة). SQLite يعني **نسخة واحدة بس** (Single instance) وVolume
دائم لقاعدة البيانات ومفاتيح Data Protection.

```bash
docker build -t ehgezly-api .
docker run -d --name ehgezly-api \
  -p 5080:5080 \
  -v ehgezly-data:/var/lib/ehgezly \
  --env-file /path/to/ehgezly.env \
  ehgezly-api
```

حط المضيف ورا HTTPS (شهادة من المضيف أو Reverse Proxy زي
`deploy/Caddyfile.example` / `deploy/nginx-ehgezly.conf.example`) بحيث الباك
إند يبقى واصل على عنوان زي `https://api.دومينك` — ده اللي هيبقى
`BACKEND_ORIGIN`. الأفضل إن الباك إند ما يكونش مكشوف للعامة إلا عبر
Cloudflare/البروكسي إن أمكن عند المضيف.

**متغيرات بيئة الباك إند المطلوبة (الأسماء فقط — القيم سرية وما تتكتبش في أي ملف بالمشروع):**

| المتغير | ملحوظة |
|---|---|
| `ASPNETCORE_ENVIRONMENT=Production` | إجباري |
| `DemoMode=false` | إجباري، ما يتغيرش |
| `Jwt__Key` | سر قوي ≥64 بايت عشوائي (base64) |
| `PasswordReset__Key` | سر مستقل قوي |
| `AllowedHosts` | دومين الباك إند (وأي Host بيوصله عبر البروكسي) |
| `Cors__AllowedOrigins__0` | دومين Pages بالظبط، HTTPS، من غير `/` أخيرة |
| `ConnectionStrings__Default` | مسار SQLite داخل الـVolume |
| `Database__Provider=Sqlite` و`Database__MigrateOnStartup` | حسب خطة الـMigrations في `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md` |
| `DataProtection__KeysDirectory` | داخل الـVolume الدائم |
| `Payments__Provider` / `Payments__OnlineEnabled` | الدفع الأونلاين مقفول لحد ما يتركب مزوّد حقيقي |
| `ForwardedHeaders__KnownProxies__0` أو `ForwardedHeaders__KnownNetworks__0` | شبكة البروكسي اللي قدام الباك إند فقط، عشان الـIP الحقيقي في الـRate Limit والتدقيق |
| `AdminBootstrap__Enabled` + `EHGEZLY_BOOTSTRAP_ADMIN_*` | مرة واحدة لإنشاء أول PlatformAdmin، وبعدين اقفلها وامسح المتغيرات |

راجع `deploy/appsettings.Production.example.json` و
`docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md` للتفاصيل الكاملة قبل أول تشغيل.

تحقق إن الباك إند صاحي: افتح `https://api.دومينك/api/health/live` لازم يرجّع 200.

### 2) انشر الفرونت على Cloudflare Pages

**الطريقة الأسهل — من GitHub:**

1. ادخل Cloudflare Dashboard ← Workers & Pages ← Create ← Pages ←
   Connect to Git واختر مستودع المشروع.
2. إعدادات البناء:
   - Build command: `cd frontend && npm ci && npm run build`
   - Build output directory: `backend/EhGezly.Api/wwwroot`
   - Root directory: `/` (جذر المشروع، عشان `functions/` و`wrangler.toml` يتقروا)
3. قبل أول Deploy أو بعده مباشرة: Settings ← Environment variables ←
   أضف `BACKEND_ORIGIN` = عنوان الباك إند HTTPS (من غير `/` أخيرة)،
   للإنتاج والمعاينة.
4. Deploy. هتاخد دومين `ehgezly.pages.dev`.

**أو من جهازك بـWrangler:**

```powershell
cd C:\Users\mohamed\Desktop\ehgezly-dotnet-react\frontend
npm ci
npm run build
cd ..
npx wrangler pages deploy backend\EhGezly.Api\wwwroot --project-name ehgezly
```

وبعدين حط `BACKEND_ORIGIN` من الـDashboard زي فوق (أو
`npx wrangler pages secret put BACKEND_ORIGIN --project-name ehgezly`).

> ملحوظة: البناء بيكتب في `backend/EhGezly.Api/wwwroot` — نفس مخرجات
> التشغيل المحلي بالظبط، فالتشغيل المحلي على `:5080` يفضل شغال زي ما هو.

### 3) دومين مخصص وTLS

Pages ← مشروعك ← Custom domains ← أضف دومينك، وCloudflare هيظبط الـDNS
والشهادة تلقائيًا لو الدومين عنده. بعد ما الدومين يشتغل:

- حدّث `Cors__AllowedOrigins__0` عند الباك إند للدومين النهائي وأعد تشغيله.
  (روابط إعادة تعيين كلمة المرور نسبية `/#resetPassword=…` وتُبنى على دومين
  الفرونت الحالي، فلا تحتاج إعداد دومين عام منفصل.)
- جرّب: الصفحة الرئيسية، تسجيل الدخول، حجز، وتابع الدور (SignalR).

### 4) تجربة محلية لشكل Pages قبل النشر (اختياري)

```powershell
cd C:\Users\mohamed\Desktop\ehgezly-dotnet-react
Copy-Item .dev.vars.example .dev.vars   # BACKEND_ORIGIN=http://localhost:5080
npx wrangler pages dev backend\EhGezly.Api\wwwroot
```

مع الباك إند شغال محليًا على `:5080`، هتشوف الفرونت والبروكسي شغالين زي
الإنتاج بالظبط.

---

## (ب) معاينة مؤقتة بـCloudflare Tunnel من جهازك

دي للعرض السريع على حد بره شبكتك، **مش نشر دائم**، والرابط بيموت لما تقفل
الـTunnel. من غير حساب Cloudflare حتى (Quick Tunnel).

> ⚠️ **بيانات تجريبية فقط.** ما تشغّلش الـTunnel على قاعدة بيانات فيها مرضى
> حقيقيين، وما تستخدمش `run.bat` (DemoMode) معاه أبدًا.

### 1) ثبّت cloudflared (مرة واحدة)

```powershell
winget install --id Cloudflare.cloudflared
```

### 2) شغّل الباك إند بوضع آمن للعرض (من غير DemoMode)

استخدم قاعدة بيانات تجريبية منفصلة وحسابات بباسوردات قوية ما اتنشرتش.
مثال PowerShell — بدّل القيم السرية بقيمك وما تحفظهاش في ملف بالمشروع:

```powershell
cd C:\Users\mohamed\Desktop\ehgezly-dotnet-react
$env:ASPNETCORE_ENVIRONMENT = 'Production'
$env:DemoMode = 'false'
$env:Jwt__Key = '<سر-قوي-64-بايت-base64>'
$env:PasswordReset__Key = '<سر-قوي-مستقل>'
$env:AllowedHosts = '*'
$env:Cors__AllowedOrigins__0 = 'https://placeholder.invalid'
$env:ConnectionStrings__Default = 'Data Source=C:\ehgezly-preview\ehgezly.db'
$env:Database__MigrateOnStartup = 'true'
$env:DataProtection__KeysDirectory = 'C:\ehgezly-preview\keys'
dotnet run --project backend\EhGezly.Api -c Release --urls http://localhost:5080
```

ملحوظات: `AllowedHosts='*'` هنا مقبول **للمعاينة المؤقتة بس** لأن دومين
الـTunnel عشوائي وبيتغير كل مرة؛ في النشر الدائم حط الدومين الحقيقي.
و`Cors__AllowedOrigins__0` قيمة شكلية لأن الفرونت والـAPI على نفس أصل
الـTunnel فمفيش CORS فعلي، لكن الباك إند بيطلب أصل HTTPS صريح في الإنتاج.
أول PlatformAdmin يتعمل بآلية الـBootstrap الموثقة في الـRunbook، أو
جرّب بحسابات تجريبية زرعتها بنفسك في قاعدة المعاينة.

### 3) افتح الـTunnel (نافذة PowerShell تانية)

```powershell
cloudflared tunnel --url http://localhost:5080
```

هيطبع رابط `https://something.trycloudflare.com` — ده رابط المعاينة.
اقفله بـCtrl+C في أي وقت، والرابط يموت فورًا.

---

## (ج) قائمة تحقق قبل أي بيانات مرضى حقيقية

النشر فوق بيخلي الموقع **واصل**، لكنه لوحده ما بيخليهوش جاهز لبيانات
مرضى حقيقية. قبل الخطوة دي لازم على الأقل:

- [ ] نسخ احتياطي مجدول ومشفّر وخارج المضيف + تجربة استرجاع فعلية
      (شوف `deploy/ehgezly-backup.*.example` و`docs/DATABASE_BACKUP_LINEAGE.md`).
- [ ] دومين نهائي + TLS على الفرونت والباك إند، و`AllowedHosts`/CORS مقفولين عليه.
- [ ] أسرار إنتاجية مولّدة عشوائيًا ومحفوظة في مدير أسرار، وتدوير أي سر اتشارك قبل كده.
- [ ] `DemoMode=false` مؤكد في الإنتاج، ولا حسابات تجريبية في قاعدة الإنتاج.
- [ ] مزوّد دفع حقيقي لو الدفع الأونلاين هيتفعّل. (البريد/SMTP ملغي بقرار منتج — لا متطلبات بريد للنشر؛ استعادة كلمة المرور برابط سري من الأدمن.)
- [ ] مراقبة وتنبيهات (صحة، أخطاء، امتلاء قرص الـVolume).
- [ ] مراجعة خصوصية/قانونية لبيانات المرضى وسياسات الاحتفاظ والحذف.
- [ ] اختبار فعلي على المضيف الحقيقي: حجز كامل، دور SignalR، موبايل، واسترجاع نسخة احتياطية.
- [ ] خطة تحديث: Migrations على نسخة احتياطية أولًا، وDeploy فرونت وباك إند بترتيب آمن.

التفاصيل الكاملة في `docs/PRODUCTION_DEPLOYMENT_RUNBOOK.md`.
