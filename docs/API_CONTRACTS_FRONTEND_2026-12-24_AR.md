# عقود API للفرونت — منطق الأعمال/التقارير — 2026-12-24

وثيقة للجزء المسؤول عن الواجهة. كل ما يلي منفّذ في الباك إند ومغطى باختبارات
(`BusinessLogicFixTests`). المصادقة كالمعتاد (كوكي/JWT + هيدر CSRF للطفرات).

## 1) تصدير تقارير CSV (جديد)

`GET /api/admin/reports/export.csv?from=yyyy-MM-dd&to=yyyy-MM-dd`

- **الصلاحية:** `PlatformAdmin` فقط (غيره 403).
- `from`/`to` اختياريان؛ الافتراضي اليوم-90 إلى اليوم+90 (بتوقيت القاهرة).
- نافذة أكبر من 366 يومًا → `400 { code: "report_window_too_large" }`.
- تاريخ غير صالح أو نهاية قبل بداية → `400 { code: "invalid_date_range" }`
  (لا يوجد قصّ صامت للنافذة كما في تقرير JSON).
- **الرد:** ملف `text/csv; charset=utf-8` باسم
  `ehgezly-report-yyyyMMdd-yyyyMMdd.csv`، UTF-8 مع BOM (العربي يفتح سليمًا في Excel).
- **الأعمدة:** `clinic_id, clinic_name, appointments, completed, cancelled,
  no_show, pending_holds, paid_count, gross_captured, refunded, net_revenue`
  — صف لكل عيادة (حتى بلا حجوزات في النافذة) + صف أخير `clinic_id` فارغ
  واسمه «الإجمالي». المبالغ بصيغة `0.00` (جنيه).
- لا توجد أي بيانات مرضى/أطباء؛ اسم العيادة هو النص الحر الوحيد وهو محمي من
  CSV/formula injection (بادئة `'` عند الحاجة) — لا تعيد معالجته في الواجهة.
- التنزيل من المتصفح: الرابط يحتاج الكوكي؛ استخدم `fetch` + `blob` أو تنقّل
  مباشر لنفس الأصل. التصدير يُسجَّل في الـaudit (`report.exported`).

## 2) ضربات عدم الحضور — أدمن (بلا واجهة حاليًا)

`GET /api/admin/no-show-strikes?userId={id}&skip=&take=`

- `PlatformAdmin` فقط. `userId` اختياري (فلترة بحساب المريض المالك).
- ترقيم: `skip` افتراضي 0 (حد 100000)، `take` افتراضي 100 (حد 500)؛
  العدد الكلي في هيدر `X-Total-Count`. الرد مصفوفة مرتبة بالأحدث:
  `{ id, userId, patientId, appointmentId, kind, points, createdAtUtc,
  expiresAtUtc, revokedAtUtc, revokedByUserId, revokeReason }`
  (`kind`: `LateCancel|AutoCancelUnconfirmed|NoShow|QueueNoShow|AutoNoShow`؛
  التواريخ ISO UTC، و`revokedAtUtc: null` = ضربة نشطة).
- ملحوظة: لا توجد أسماء مرضى في الرد (PII)؛ اعرض `userId/patientId` أو اربط
  من شاشة مستخدمين موجودة.

`POST /api/admin/no-show-strikes/{id}/revoke` — جسم `{ reason: string }`
(3–300 حرف، إلزامي). الرد نفس كائن الضربة بعد الإلغاء. تكرار الإلغاء آمن
(idempotent، 200 بنفس الحالة). غير موجود → `404 { error: "no_show_strike_not_found" }`.

## 3) حل محاولة دفع قيد التسوية — أدمن (بلا واجهة حاليًا)

`POST /api/admin/payments/attempts/{attemptId}/resolve` — جسم اختياري
`{ reason?: string }` (حتى 300 حرف؛ يُقبل ولا يُخزَّن حاليًا — لا تعتمد على ظهوره).

- `PlatformAdmin` فقط. معناه: الأدمن تحقق من المزوّد أنه لا يوجد تحصيل قائم
  (أو استُرد خارجيًا)، فتُغلق المحاولة `Failed/admin_resolved` ويستطيع المريض
  الدفع من جديد. **اعرض تحذير تأكيد واضحًا قبل الاستدعاء.**
- نجاح → `200 { attemptId, status: "Failed", replayed: false }`؛ تكرار الحل
  → `200 { ..., replayed: true }`.
- محاولة ليست قيد التسوية → `409 { code: "attempt_not_in_reconciliation" }`.
- غير موجودة → `404 { code: "payment_attempt_not_found" }`.
- لاكتشاف المحاولات المعلّقة: عدّاد `reconciliationExceptions` في
  `GET /api/admin/reports`، وقائمة الدفعات `GET /api/admin/payments`.

## 4) عدّاد الإشعارات غير المقروءة (بلا واجهة حاليًا)

`GET /api/notifications/unread-count` — أي مستخدم مسجل؛ الرد `{ count: number }`
للمستخدم الحالي فقط. مناسب لشارة الجرس (poll خفيف أو بعد كل تحديث).
القراءة: `POST /api/notifications/{id}/read` و`POST /api/notifications/read-all`
(موجودان)، والقائمة `GET /api/notifications?pageSize=&beforeId=`.

إشعار جديد يصل المرضى تلقائيًا عند تقليص جدول/إغلاق جلسة فوق حجز قائم
(عنوانه «تنبيه: تغيّر في جلسة موعدك»، و`relatedAppointmentId` مضبوط) — لا
تحتاج الواجهة أي منطق خاص، يظهر في قائمة الإشعارات والعدّاد.

## 5) تغييرات سلوكية تمس الواجهة

- **حُذف** `POST /api/admin/sessions` (إنشاء جلسة يدوية). الجلسات تُولَّد من
  الجداول/الاستثناءات فقط. أي زر/نموذج إنشاء جلسة يدوية في الواجهة يجب أن يزول.
  إغلاق جلسة ما زال موجودًا: `POST /api/admin/sessions/{id}/close` والرد صار
  `{ ok, bookedCount, notifiedCount }` (`notifiedCount` = مرضى أُشعروا الآن).
- ردود `sync` في عمليات الجداول/الاستثناءات/العيادات صار فيها حقل إضافي
  `notified` (عدد إشعارات المرضى المرسلة بسبب التغيير) — يمكن عرضه كتأكيد.
- حدود صارت صارمة تحت التزامن (لا تغيير في العقد): تجاوز الحد اليومي للطبيب
  أو سعة الجلسة → `409` برسالة عربية؛ أكثر من 3 حجوزات مؤقتة غير مدفوعة →
  `409 { code: "too_many_holds" }`؛ انشغال لحظي نادر →
  `409 { code: "booking_busy_retry" }` (أعد المحاولة بعد لحظة).
- مفاتيح idempotency للدفع/الاسترداد صارت مقيدة بالمستخدم خادميًا: نفس
  المفتاح من حسابين مختلفين عمليتان مستقلتان. عقد العميل كما هو (مفتاح
  8–100 حرف `[A-Za-z0-9_.:-]`، ثابت عند إعادة محاولة نفس العملية).
- حد العائلة (20) وحد عيادات الطبيب (10) صارا صارمين تحت التزامن:
  `409 { code: "family_limit" }` / `409 { code: "clinic_limit" }` كما كانا.

## ملحق دمج (schema اختيارية لاحقة — لم تُنفذ تجنبًا لتعارض snapshot)

لا يحتاج أي بند منفذ أعلاه migration. تحسينات schema مقترحة لاحقًا فقط:
1. `PaymentAttempts.ActorUserId int NULL` + `PaymentRefundRequests.ActorUserId int NULL`
   واستبدال فهرس `IdempotencyKey` الفريد بفهرس مركب `(ActorUserId, IdempotencyKey)`
   (حاليًا التقييد ببادئة `u{userId}:` داخل المفتاح المخزن، بلا schema).
2. `Notifications.EventKey nvarchar(200) NULL` + فهرس فريد مرشح
   `(UserID, RelatedAppointmentID, EventKey)` لتقوية منع تكرار إشعارات
   تقليص/إغلاق الجلسة (حاليًا منع التكرار بفحص العنوان+النص الحتمي).
3. `PaymentAttempts.ResolveReason nvarchar(300) NULL` إن أُريد حفظ سبب حل
   محاولة التسوية الذي تقبله الواجهة حاليًا دون تخزين.

## تحديث الدمج (نُفذ في نفس اليوم — migration `20261224090000_MergeFkOwnershipEventKey`)

- الواجهات صارت موجودة: زر رابط إعادة التعيين عند الاستقبال (في صف الحجز)،
  صفحة «ضربات عدم الحضور» عند الأدمن (قائمة + إلغاء بسبب)، وقسم «محاولات دفع
  قيد التسوية» في صفحة مدفوعات الأدمن (حل بسبب اختياري مع تحذير تأكيد).
- اكتشاف المحاولات: أُضيف `GET /api/admin/payments/attempts/reconciliation`
  (أدمن فقط، الأحدث أولًا، ترقيم `skip/take` و`X-Total-Count`؛ الرد
  `{attemptId, appointmentId, purpose, provider, amountMinor, currency,
  status, failureCode, createdAtUtc, expiresAtUtc}` بلا بيانات مرضى).
- بنود الملحق أعلاه نُفذت: `Notifications.EventKey` + فهرس فريد مرشح
  `(UserID, RelatedAppointmentID, EventKey)` (إشعارات التقليص تُكتب بمفتاح
  `session-change:{sessionId}:{state}`)، و`PaymentAttempts.ResolveReason` +
  `ResolvedByUserId` (سبب الحل يُحفظ الآن)، و`ActorUserId` في
  `PaymentAttempts`/`PaymentRefundRequests` (يُملأ عند الإنشاء؛ فهرس
  idempotency الفريد باقٍ كما هو مع بادئة `u{userId}:` — الفهرس المركب
  `(ActorUserId, IdempotencyKey)` لم يُنفذ لأنه يغيّر عقد التخزين بلا فائدة
  حالية ما دام المفتاح المخزن مقيدًا بالمستخدم أصلًا).
- تقوية FK: `Doctors.RequestedClinicID` وأعمدة الفاعل/المؤلف أصبحت FK حقيقية
  (SetNull للبيانات التاريخية الاختيارية، Restrict للمؤلفية؛ بلا حذف
  متسلسل جديد). أعمدة فاعل سجلات التاريخ append-only
  (`CareCaseHistories`/`CareFollowUpEvents`/`AuditLogs`) بقيت snapshots
  عمدًا حتى لا يمنع حذف/تعطيل مستخدم بقاء التاريخ.
