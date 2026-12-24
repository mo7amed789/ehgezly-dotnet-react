import type { Lang } from './i18n';

export interface StaticSection {
  heading: string;
  body: string[];
}

export interface StaticPage {
  title: string;
  intro: string;
  sections: StaticSection[];
}

export type StaticKey = 'about' | 'faq' | 'privacy' | 'terms';

export const staticPages: Record<Lang, Record<StaticKey, StaticPage>> = {
  ar: {
    about: {
      title: 'عن احجزلي',
      intro: 'احجزلي منصة مصرية متخصصة في حجز مواعيد الكشف الطبي، تربط المرضى بالأطباء والعيادات بطريقة بسيطة وشفافة.',
      sections: [
        {
          heading: 'رؤيتنا',
          body: [
            'نؤمن أن الحصول على الرعاية الصحية يبدأ من لحظة الحجز. لذلك نبني تجربة تتيح لك معرفة الطبيب المناسب، ومقارنة أسعار الكشف، ومعرفة مواعيد العمل الحقيقية قبل أن تغادر منزلك.',
            'نعمل على تقليل الانتظار والازدحام في العيادات عبر نظام أدوار رقمي واضح لكل جلسة طبيب.',
          ],
        },
        {
          heading: 'ماذا نقدم؟',
          body: [
            'دليل شامل للأطباء والعيادات مع التخصصات، العناوين، أسعار الكشف، ومواعيد العمل الأسبوعية.',
            'حجز إلكتروني فوري لك أو لأفراد عائلتك، مع إمكانية الدفع أونلاين أو نقداً في العيادة.',
            'بوابات مخصصة للأطباء وموظفي الاستقبال وإدارة المنصة لإدارة الحجوزات وقوائم الانتظار والمدفوعات والتقارير.',
          ],
        },
        {
          heading: 'قيمنا',
          body: [
            'الشفافية في الأسعار والمواعيد، والخصوصية في التعامل مع بيانات المرضى، والاعتماد على أدلة واضحة في كل خطوة.',
          ],
        },
      ],
    },
    faq: {
      title: 'الأسئلة الشائعة',
      intro: 'إجابات سريعة على أكثر ما يسأل عنه المرضى والأطباء.',
      sections: [
        {
          heading: 'كيف أحجز موعداً؟',
          body: [
            'أنشئ حساباً أو سجّل الدخول، ثم ابحث عن الطبيب أو التخصص، اختر العيادة والتاريخ والوقت المناسب، وحدد المريض (نفسك أو أحد أفراد العائلة).',
            'يمكنك اختيار الدفع نقداً في العيادة ليتم تأكيد الحجز فوراً، أو الدفع أونلاين لتثبيت الموعد مؤقتاً لمدة 15 دقيقة وإتمام الدفع إلكترونياً.',
          ],
        },
        {
          heading: 'ماذا يحدث إذا اخترت الدفع أونلاين ولم أدفع؟',
          body: [
            'يبقى الموعد محجوزاً لك لمدة 15 دقيقة فقط. إذا انتهت المهلة دون إتمام الدفع يُلغى الحجز تلقائياً ويُتاح الموعد لغيرك.',
            'يمكنك أيضاً الذهاب إلى العيادة ودفع الرسوم نقداً قبل انتهاء المهلة، وسيتحول الحجز تلقائياً إلى مؤكد.',
          ],
        },
        {
          heading: 'هل يمكنني إلغاء أو إعادة جدولة الحجز؟',
          body: [
            'نعم، ما دام الحجز غير مدفوع. الحجز المدفوع يحتاج إلى استرداد المبلغ أولاً من إدارة المنصة ثم يمكن إلغاؤه أو إعادة جدولته.',
            'يمكن إعادة جدولة الحجوزات المؤكدة غير المدفوعة إلى موعد آخر متاح، ويُحرَّر الموعد الأصلي للآخرين.',
          ],
        },
        {
          heading: 'هل يمكنني الحجز لأفراد عائلتي؟',
          body: [
            'نعم، أضف أبناءك أو المعالين المسموح لك بإدارتهم من صفحة "أفراد العائلة" ثم اختر لمن تريد الحجز عند إتمام الموعد.',
          ],
        },
        {
          heading: 'كيف تُحسب أسعار الكشف؟',
          body: [
            'سعر الكشف تحدده العيادة لكل طبيب ويظهر بوضوح قبل تأكيد الحجز، ولا توجد رسوم خفية. الأسعار المعروضة بالجنيه المصري.',
          ],
        },
        {
          heading: 'نسيت كلمة المرور، ماذا أفعل؟',
          body: [
            'لا نرسل روابط إعادة تعيين كلمة المرور بالبريد الإلكتروني. اطلب من الاستقبال أو إدارة المنصة رابطًا سريًا لمرة واحدة؛ سيُسلَّم لك شخصيًا أو عبر وسيلة تثق بها، ومنه تعيّن كلمة مرور جديدة.',
            'يمكنك أيضًا إرسال طلب استعادة من صفحة «نسيت كلمة المرور؟» لتصل الإدارة، وستتواصل معك بالرابط السري إن كان الحساب موجودًا.',
          ],
        },
      ],
    },
    privacy: {
      title: 'سياسة الخصوصية',
      intro: 'نحترم خصوصيتك ونلتزم بحماية بياناتك الشخصية والصحية.',
      sections: [
        {
          heading: 'البيانات التي نجمعها',
          body: [
            'بيانات الحساب: الاسم الكامل، البريد الإلكتروني، رقم الهاتف.',
            'بيانات المرضى التابعين: الاسم وصلة القرابة ورقم الهاتف إن وُجد.',
            'بيانات الحجوزات: الطبيب والعيادة والموعد والسبب والإجراءات والمدفوعات والتقييمات.',
          ],
        },
        {
          heading: 'كيف نستخدم البيانات؟',
          body: [
            'لتشغيل خدمة الحجز وإدارة قوائم الانتظار وعرض إشعارات الحجز والإلغاء والتذكير داخل المنصة فقط؛ لا نرسل بريدًا إلكترونيًا ولا نؤكد البريد.',
            'لتمكين العيادات وموظفي الاستقبال من تقديم الخدمة، ولإعداد تقارير مجمعة للإدارة.',
            'لا نبيع بياناتك ولا نشاركها مع أطراف خارجية لأغراض تسويقية.',
          ],
        },
        {
          heading: 'حقوقك',
          body: [
            'يمكنك تحديث بياناتك أو التواصل معنا لطلب تصحيحها. تُعرض التقييمات مع اسم مختصر للمريض فقط لحماية الخصوصية.',
            'في بيئة الإنتاج تُخزَّن كلمات المرور بصيغة مجزأة (Hash) ولا تُسجَّل محاولات الدخول بكلمات المرور.',
          ],
        },
      ],
    },
    terms: {
      title: 'شروط الاستخدام',
      intro: 'باستخدامك منصة احجزلي فإنك توافق على الشروط التالية.',
      sections: [
        {
          heading: 'طبيعة الخدمة',
          body: [
            'احجزلي منصة وسيطة لتنظيم مواعيد الكشف بين المرضى والأطباء والعيادات. تقديم الخدمة الطبية مسؤولية الطبيب والعيادة المرخصة.',
            'المحتوى المعروض (أسعار، مواعيد، تقييمات) للاسترشاد، وقد تحدث فروق تُحدَّد في العيادة.',
          ],
        },
        {
          heading: 'التزامات المستخدم',
          body: [
            'إدخال بيانات صحيحة عند التسجيل والحجز وعدم انتحال شخصية الآخرين.',
            'عدم إساءة استخدام التقييمات أو الحجز المتكرر دون حضور أو إزعاج العيادات.',
          ],
        },
        {
          heading: 'الحجوزات والمدفوعات',
          body: [
            'الحجز المؤقت بالدفع أونلاين صالح لمدة 15 دقيقة. المدفوعات المعروضة في البيئة التجريبية محاكاة ولا تتم فيها عمليات خصم حقيقية.',
            'الاسترداد متاح للحجوزات المدفوعة وفق سياسة العيادة عبر إدارة المنصة، ويُسترد على دفعات أو دفعة كاملة.',
          ],
        },
        {
          heading: 'تعديل الشروط',
          body: ['قد نحدّث هذه الشروط من وقت لآخر، ويستمر استخدامك للمنصة بعد التحديث بموافقتك على النسخة الجديدة.'],
        },
      ],
    },
  },
  en: {
    about: {
      title: 'About Eh Gezly',
      intro: 'Eh Gezly is an Egyptian platform dedicated to booking medical consultations, connecting patients with doctors and clinics simply and transparently.',
      sections: [
        {
          heading: 'Our vision',
          body: [
            'We believe better healthcare starts at the moment of booking. We build an experience that lets you find the right doctor, compare consultation fees and see real working hours before leaving home.',
            'We reduce waiting and crowding at clinics with a clear digital queue per doctor session.',
          ],
        },
        {
          heading: 'What we offer',
          body: [
            'A full directory of doctors and clinics with specialties, addresses, fees and weekly working hours.',
            'Instant online booking for you or your family, with online payment or cash at the clinic.',
            'Dedicated portals for doctors, receptionists and platform administrators to manage appointments, queues, payments and reports.',
          ],
        },
        {
          heading: 'Our values',
          body: ['Transparent prices and schedules, privacy-first handling of patient data, and clear evidence behind every step.'],
        },
      ],
    },
    faq: {
      title: 'Frequently asked questions',
      intro: 'Quick answers to what patients and doctors ask most.',
      sections: [
        {
          heading: 'How do I book an appointment?',
          body: [
            'Create an account or sign in, search by doctor or specialty, choose the clinic, date and time, and pick the patient (yourself or a family member).',
            'Pay cash at the clinic for immediate confirmation, or pay online to hold the slot for 15 minutes and complete payment.',
          ],
        },
        {
          heading: 'What happens if I choose online payment and do not pay?',
          body: [
            'The slot is held for 15 minutes only. If the hold expires unpaid, the booking is cancelled automatically and the slot is released.',
            'You can also pay cash at the clinic before the hold expires and the booking converts to confirmed.',
          ],
        },
        {
          heading: 'Can I cancel or reschedule?',
          body: [
            'Yes, as long as the appointment is unpaid. A paid appointment needs a refund from the platform administration first, then it can be cancelled or rescheduled.',
            'Unpaid confirmed bookings can be rescheduled to another available slot, and the original slot is released.',
          ],
        },
        {
          heading: 'Can I book for family members?',
          body: ['Yes. Add your children or dependents from the Family members page, then choose who the appointment is for.'],
        },
        {
          heading: 'How are fees set?',
          body: ['Each clinic sets the consultation fee for its doctors. The exact fee is shown before you confirm; prices are in EGP.'],
        },
        {
          heading: 'I forgot my password. What do I do?',
          body: [
            'We do not email password-reset links. Ask reception or the platform administration for a secret one-time link; it is handed to you in person or through a channel you trust, and you set a new password from it.',
            'You can also send a recovery request from the “Forgot password?” page so administration sees it; they will reach you with the secret link if the account exists.',
          ],
        },
      ],
    },
    privacy: {
      title: 'Privacy policy',
      intro: 'We respect your privacy and are committed to protecting your personal and health data.',
      sections: [
        {
          heading: 'Data we collect',
          body: [
            'Account data: full name, email address and phone number.',
            'Dependent data: name, relationship and phone number if provided.',
            'Booking data: doctor, clinic, time, visit reason, actions, payments and reviews.',
          ],
        },
        {
          heading: 'How we use data',
          body: [
            'To operate booking and queues and to show booking, cancellation and reminder notifications inside the platform only; we do not send email and there is no email verification step.',
            'To let clinics and receptionists deliver the service and to produce aggregated reports for administrators.',
            'We never sell your data or share it with third parties for marketing.',
          ],
        },
        {
          heading: 'Your rights',
          body: [
            'You can update your data or contact us to request corrections. Reviews show only an abbreviated patient name.',
            'In production, passwords are stored hashed and never logged in plain text.',
          ],
        },
      ],
    },
    terms: {
      title: 'Terms of use',
      intro: 'By using Eh Gezly you agree to the following terms.',
      sections: [
        {
          heading: 'Nature of the service',
          body: [
            'Eh Gezly is an intermediary platform organising consultation bookings between patients, doctors and clinics. Medical care remains the responsibility of the licensed doctor and clinic.',
            'Displayed content (fees, hours, reviews) is guidance and may vary at the clinic.',
          ],
        },
        {
          heading: 'User obligations',
          body: [
            'Provide accurate registration and booking details and do not impersonate others.',
            'Do not abuse reviews, spam bookings or disrupt clinics.',
          ],
        },
        {
          heading: 'Bookings and payments',
          body: [
            'Online-payment holds last 15 minutes. Payments in the demo environment are simulated; no real charges occur.',
            'Refunds for paid bookings follow the clinic policy via platform administration and may be partial or full.',
          ],
        },
        {
          heading: 'Changes to terms',
          body: ['We may update these terms; continuing to use the platform after an update means you accept the new version.'],
        },
      ],
    },
  },
};

// Index matches .NET DayOfWeek: 0 = Sunday … 6 = Saturday.
export const dayNames: Record<Lang, string[]> = {
  ar: ['الأحد', 'الاثنين', 'الثلاثاء', 'الأربعاء', 'الخميس', 'الجمعة', 'السبت'],
  en: ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'],
};
