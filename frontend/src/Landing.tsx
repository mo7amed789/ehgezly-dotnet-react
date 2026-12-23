import { useEffect, useMemo, useRef, useState } from 'react';
import type { Clinic, DoctorCard, Specialization } from './api';
import { specialtyName, type Dict, type Lang } from './i18n';
import { staticPages } from './content';
import { initials, money } from './time';
import { Icon } from './components/ui';

/**
 * Public landing (approved glass-hero design language), wired only to the
 * real public API data already loaded by App (doctors / clinics /
 * specializations). No invented doctors, stats or reviews: empty API data
 * renders honest empty states. Booking goes through the existing
 * login-gated flow via onBook. Code-split with React.lazy from App.tsx.
 */
export interface LandingProps {
  t: Dict;
  lang: Lang;
  doctors: DoctorCard[];
  clinics: Clinic[];
  specs: Specialization[];
  onSearch: (query: string, specId: string) => void;
  onBook: (doctor: DoctorCard) => void;
  onBrowseAll: () => void;
  onSignIn: () => void;
  onRegister: () => void;
}

function usePrefersReducedMotion(): boolean {
  const [reduced, setReduced] = useState(() =>
    typeof window !== 'undefined'
    && window.matchMedia('(prefers-reduced-motion: reduce)').matches);
  useEffect(() => {
    const mq = window.matchMedia('(prefers-reduced-motion: reduce)');
    const onChange = () => setReduced(mq.matches);
    mq.addEventListener('change', onChange);
    return () => mq.removeEventListener('change', onChange);
  }, []);
  return reduced;
}

/**
 * Original calm "breathing" particle field: slow-drifting soft dots whose
 * radius and opacity swell and settle on offset sine cycles, like slow
 * breaths. Turquoise / mint / pale-navy on the hero. Guards: static single
 * frame under prefers-reduced-motion, devicePixelRatio capped, particle
 * count scaled by width, paused offscreen or when the tab is hidden, and
 * fully cleaned up on unmount.
 */
function BreathingParticles() {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const reduced = usePrefersReducedMotion();

  useEffect(() => {
    const canvas = canvasRef.current;
    const ctx = canvas?.getContext('2d');
    if (!canvas || !ctx) return undefined;

    const palette = ['20,184,166', '94,234,212', '186,240,232', '147,197,253'];
    interface Particle {
      x: number; y: number; vx: number; vy: number;
      baseR: number; phase: number; speed: number; color: string;
    }
    let particles: Particle[] = [];
    let width = 0;
    let height = 0;
    let raf = 0;
    let running = false;
    let visible = true;

    const resize = () => {
      const rect = canvas.getBoundingClientRect();
      width = Math.max(1, rect.width);
      height = Math.max(1, rect.height);
      const dpr = Math.min(window.devicePixelRatio || 1, 1.5);
      canvas.width = Math.round(width * dpr);
      canvas.height = Math.round(height * dpr);
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      const count = Math.max(22, Math.min(84, Math.round(width / 15)));
      particles = Array.from({ length: count }, (_, i) => ({
        x: Math.random() * width,
        y: Math.random() * height,
        vx: (Math.random() - 0.5) * 0.14,
        vy: (Math.random() - 0.5) * 0.1,
        baseR: 1.4 + Math.random() * 3.2,
        phase: Math.random() * Math.PI * 2,
        speed: 0.00035 + Math.random() * 0.00045,
        color: palette[i % palette.length],
      }));
    };

    const draw = (now: number) => {
      ctx.clearRect(0, 0, width, height);
      for (const p of particles) {
        // One slow breath: 0..1 swell, eased by the sine itself.
        const breath = 0.5 + 0.5 * Math.sin(now * p.speed * Math.PI * 2 + p.phase);
        const r = p.baseR * (0.75 + breath * 0.9);
        const alpha = 0.1 + breath * 0.38;
        const glow = ctx.createRadialGradient(p.x, p.y, 0, p.x, p.y, r * 3.2);
        glow.addColorStop(0, `rgba(${p.color},${alpha})`);
        glow.addColorStop(1, `rgba(${p.color},0)`);
        ctx.fillStyle = glow;
        ctx.beginPath();
        ctx.arc(p.x, p.y, r * 3.2, 0, Math.PI * 2);
        ctx.fill();
        ctx.fillStyle = `rgba(${p.color},${Math.min(0.85, alpha + 0.25)})`;
        ctx.beginPath();
        ctx.arc(p.x, p.y, Math.max(0.8, r * 0.45), 0, Math.PI * 2);
        ctx.fill();
      }
    };

    const tick = (now: number) => {
      if (!running) return;
      for (const p of particles) {
        p.x += p.vx;
        p.y += p.vy;
        if (p.x < -12) p.x = width + 12;
        if (p.x > width + 12) p.x = -12;
        if (p.y < -12) p.y = height + 12;
        if (p.y > height + 12) p.y = -12;
      }
      draw(now);
      raf = window.requestAnimationFrame(tick);
    };

    const start = () => {
      if (running || reduced) return;
      running = true;
      raf = window.requestAnimationFrame(tick);
    };
    const stop = () => {
      running = false;
      window.cancelAnimationFrame(raf);
    };
    const syncPlayback = () => {
      if (visible && !document.hidden) start();
      else stop();
    };

    resize();
    if (reduced) {
      draw(0); // one calm static frame, no animation loop
    } else {
      syncPlayback();
    }

    const onResize = () => {
      resize();
      if (reduced) draw(0);
    };
    const onVisibility = () => syncPlayback();
    window.addEventListener('resize', onResize);
    document.addEventListener('visibilitychange', onVisibility);
    const observer = new IntersectionObserver((entries) => {
      visible = entries[0]?.isIntersecting ?? true;
      syncPlayback();
    }, { threshold: 0.02 });
    observer.observe(canvas);

    return () => {
      stop();
      observer.disconnect();
      window.removeEventListener('resize', onResize);
      document.removeEventListener('visibilitychange', onVisibility);
    };
  }, [reduced]);

  return <canvas ref={canvasRef} className="landing-particles" aria-hidden="true" />;
}

/**
 * Hero video: poster first, source attached lazily when the hero enters the
 * viewport, played only while visible and motion is allowed; paused when
 * the tab is hidden or the hero scrolls away. Decorative (aria-hidden).
 */
function HeroVideo() {
  const videoRef = useRef<HTMLVideoElement>(null);
  const reduced = usePrefersReducedMotion();
  const [srcReady, setSrcReady] = useState(false);
  const [inView, setInView] = useState(false);

  useEffect(() => {
    const video = videoRef.current;
    if (!video) return undefined;
    const observer = new IntersectionObserver((entries) => {
      const hit = entries[0]?.isIntersecting ?? false;
      setInView(hit);
      if (hit) setSrcReady(true);
    }, { threshold: 0.12 });
    observer.observe(video);
    return () => observer.disconnect();
  }, []);

  useEffect(() => {
    const video = videoRef.current;
    if (!video) return undefined;
    const sync = () => {
      if (inView && srcReady && !reduced && !document.hidden) {
        void video.play().catch(() => { /* poster stays if autoplay is blocked */ });
      } else {
        video.pause();
      }
    };
    sync();
    document.addEventListener('visibilitychange', sync);
    return () => document.removeEventListener('visibilitychange', sync);
  }, [inView, srcReady, reduced]);

  return (
    <video
      ref={videoRef}
      className="landing-hero-video"
      muted
      loop
      playsInline
      preload="metadata"
      poster="/ehgezly-hero-poster.jpg"
      src={srcReady && !reduced ? '/ehgezly-hero.mp4' : undefined}
      aria-hidden="true"
      tabIndex={-1}
    />
  );
}

function featuredDoctors(doctors: DoctorCard[]): DoctorCard[] {
  const byDoctor = new Map<number, DoctorCard>();
  const sorted = [...doctors].sort((a, b) =>
    (b.rating ?? -1) - (a.rating ?? -1) || b.reviewCount - a.reviewCount);
  for (const d of sorted) {
    if (!byDoctor.has(d.doctorId)) byDoctor.set(d.doctorId, d);
  }
  return [...byDoctor.values()].slice(0, 6);
}

export function LandingTop(props: LandingProps) {
  const { t, lang, doctors, clinics, specs } = props;
  const [query, setQuery] = useState('');
  const [specId, setSpecId] = useState('');
  const sliderRef = useRef<HTMLDivElement>(null);

  const featured = useMemo(() => featuredDoctors(doctors), [doctors]);
  const uniqueDoctors = useMemo(
    () => new Set(doctors.map((d) => d.doctorId)).size, [doctors]);
  const specCounts = useMemo(() => {
    const counts = new Map<number, Set<number>>();
    for (const d of doctors) {
      if (!counts.has(d.specializationId)) counts.set(d.specializationId, new Set());
      counts.get(d.specializationId)?.add(d.doctorId);
    }
    return counts;
  }, [doctors]);
  const spotlight = featured[0] ?? null;

  const submitSearch = (e: React.FormEvent) => {
    e.preventDefault();
    props.onSearch(query.trim(), specId);
  };
  const slide = (dir: 1 | -1) => {
    const el = sliderRef.current;
    if (!el) return;
    const rtl = document.documentElement.dir === 'rtl';
    el.scrollBy({ left: dir * (rtl ? -1 : 1) * Math.min(560, el.clientWidth * 0.8), behavior: 'smooth' });
  };

  return (
    <>
      <section className="landing-hero">
        <HeroVideo />
        <BreathingParticles />
        <div className="landing-hero-shade" aria-hidden="true" />
        <div className="landing-hero-inner">
          <div className="landing-glass">
            <div className="eyebrow">{t.landingEyebrow}</div>
            <h1>{t.landingTitle}</h1>
            <p>{t.landingText}</p>
            <form className="landing-search" onSubmit={submitSearch} role="search">
              <div className="landing-search-field">
                <label htmlFor="landing-search-q">{t.landingSearchLabel}</label>
                <input id="landing-search-q" value={query} maxLength={120}
                  placeholder={t.searchPlaceholder}
                  onChange={(e) => setQuery(e.target.value)} />
              </div>
              <div className="landing-search-field">
                <label htmlFor="landing-search-spec">{t.specialty}</label>
                <select id="landing-search-spec" value={specId}
                  onChange={(e) => setSpecId(e.target.value)}>
                  <option value="">{t.allSpecialties}</option>
                  {specs.map((s) => (
                    <option key={s.id} value={s.id}>{specialtyName(s.name, lang)}</option>
                  ))}
                </select>
              </div>
              <button type="submit" className="btn landing-search-btn">
                <Icon name="search" size={18} /> {t.landingSearchBtn}
              </button>
            </form>
            {(uniqueDoctors > 0 || clinics.length > 0 || specs.length > 0) && (
              <dl className="landing-stats">
                <div><dt>{uniqueDoctors}</dt><dd>{t.landingStatDoctors}</dd></div>
                <div><dt>{clinics.length}</dt><dd>{t.landingStatClinics}</dd></div>
                <div><dt>{specs.length}</dt><dd>{t.landingStatSpecialties}</dd></div>
              </dl>
            )}
          </div>
          {spotlight && (
            <article className="landing-spotlight" aria-label={spotlight.doctorName}>
              <div className="row">
                <div className="avatar big">{initials(spotlight.doctorName)}</div>
                <div>
                  <h2>{spotlight.doctorName}</h2>
                  <div className="specialty">{specialtyName(spotlight.specialty, lang)}</div>
                  <div className="rating">
                    {spotlight.rating
                      ? `★ ${spotlight.rating} (${spotlight.reviewCount} ${t.reviews})`
                      : t.newProfile}
                  </div>
                </div>
              </div>
              <div className="between">
                <div className="price">{money(spotlight.price, t)}
                  <small>{spotlight.clinicName}</small>
                </div>
                <button type="button" className="btn" onClick={() => props.onBook(spotlight)}>
                  {t.bookNow}
                </button>
              </div>
            </article>
          )}
        </div>
      </section>

      <section className="stack landing-section" aria-labelledby="landing-specs-title">
        <div className="between">
          <div>
            <h2 id="landing-specs-title">{t.landingSpecialtiesTitle}</h2>
            <p className="muted">{t.landingSpecialtiesText}</p>
          </div>
          {specs.length > 3 && (
            <div className="row landing-slider-nav">
              <button type="button" className="btn outline small"
                aria-label={t.landingSliderPrev} onClick={() => slide(-1)}>‹</button>
              <button type="button" className="btn outline small"
                aria-label={t.landingSliderNext} onClick={() => slide(1)}>›</button>
            </div>
          )}
        </div>
        {specs.length === 0 ? (
          <div className="card empty"><p>{t.landingNoSpecialties}</p></div>
        ) : (
          <div ref={sliderRef} className="landing-spec-slider">
            {specs.map((s) => (
              <button type="button" key={s.id} className="landing-spec-card"
                onClick={() => props.onSearch('', String(s.id))}>
                <span className="stat-icon"><Icon name="doctor" size={22} /></span>
                <strong>{specialtyName(s.name, lang)}</strong>
                <small>{specCounts.get(s.id)?.size ?? 0} {t.landingDoctorsCount}</small>
              </button>
            ))}
          </div>
        )}
      </section>

      <section className="stack landing-section" aria-labelledby="landing-featured-title">
        <div className="between">
          <div>
            <h2 id="landing-featured-title">{t.landingFeaturedTitle}</h2>
            <p className="muted">{t.landingFeaturedText}</p>
          </div>
          <button type="button" className="btn outline" onClick={props.onBrowseAll}>
            {t.landingBrowseAll}
          </button>
        </div>
        {featured.length === 0 ? (
          <div className="card empty">
            <Icon name="doctor" size={42} />
            <h3>{t.noDoctors}</h3>
            <p>{t.landingNoDoctorsYet}</p>
          </div>
        ) : (
          <div className="grid">
            {featured.map((d) => (
              <article key={`${d.doctorId}-${d.clinicId}`} className="card doctor landing-doctor-card">
                <div className="row">
                  <div className="avatar big">{initials(d.doctorName)}</div>
                  <div>
                    <h3><a className="plain-link" href={`#/doctor/${d.doctorId}`}>{d.doctorName}</a></h3>
                    <div className="specialty">{specialtyName(d.specialty, lang)}</div>
                    <div className="rating">
                      {d.rating ? `★ ${d.rating} (${d.reviewCount} ${t.reviews})` : t.newProfile}
                    </div>
                  </div>
                </div>
                {d.subtitle && <div className="info">{d.subtitle}</div>}
                <div>
                  <strong><Icon name="clinic" size={16} />{' '}
                    <a className="plain-link" href={`#/clinic/${d.clinicId}`}>{d.clinicName}</a>
                  </strong>
                  <div className="muted">{d.clinicAddress}</div>
                </div>
                <div className="between">
                  <div className="price">{money(d.price, t)}
                    <small>{d.durationMinutes} {t.minutes} · {t.consultation}</small>
                  </div>
                  <div className="row">
                    <a className="btn outline small" href={`#/doctor/${d.doctorId}`}>{t.viewProfile}</a>
                    <button type="button" className="btn" onClick={() => props.onBook(d)}>
                      {t.bookNow}
                    </button>
                  </div>
                </div>
              </article>
            ))}
          </div>
        )}
      </section>
    </>
  );
}

export function LandingBottom(props: LandingProps) {
  const { t, lang } = props;
  const faq = staticPages[lang].faq.sections.slice(0, 4);
  const steps = [
    { icon: 'search', title: t.landingStep1Title, text: t.landingStep1Text },
    { icon: 'calendar', title: t.landingStep2Title, text: t.landingStep2Text },
    { icon: 'queue', title: t.landingStep3Title, text: t.landingStep3Text },
  ];
  const portals = [
    { icon: 'heart', title: t.patient, text: t.landingPortalPatientText },
    { icon: 'doctor', title: t.doctor, text: t.landingPortalDoctorText },
    { icon: 'clinic', title: t.receptionist, text: t.landingPortalReceptionText },
    { icon: 'chart', title: t.admin, text: t.landingPortalAdminText },
  ];
  return (
    <>
      <section className="stack landing-section" aria-labelledby="landing-how-title">
        <div>
          <h2 id="landing-how-title">{t.landingHowTitle}</h2>
          <p className="muted">{t.landingHowText}</p>
        </div>
        <ol className="landing-steps">
          {steps.map((s, i) => (
            <li key={s.title} className="card landing-step">
              <span className="landing-step-num" aria-hidden="true">{i + 1}</span>
              <span className="stat-icon"><Icon name={s.icon} size={22} /></span>
              <h3>{s.title}</h3>
              <p className="muted">{s.text}</p>
            </li>
          ))}
        </ol>
      </section>

      <section className="landing-queue-band" aria-labelledby="landing-queue-title">
        <div>
          <div className="eyebrow">{t.liveQueue}</div>
          <h2 id="landing-queue-title">{t.landingQueueTitle}</h2>
          <p>{t.landingQueueText}</p>
        </div>
        <button type="button" className="btn white" onClick={props.onSignIn}>
          <Icon name="queue" size={18} /> {t.landingQueueCta}
        </button>
      </section>

      <section className="stack landing-section" aria-labelledby="landing-portals-title">
        <div>
          <h2 id="landing-portals-title">{t.landingPortalsTitle}</h2>
          <p className="muted">{t.landingPortalsText}</p>
        </div>
        <div className="grid landing-portals">
          {portals.map((p) => (
            <article key={p.title} className="card landing-portal">
              <span className="stat-icon"><Icon name={p.icon} size={22} /></span>
              <h3>{p.title}</h3>
              <p className="muted">{p.text}</p>
            </article>
          ))}
        </div>
      </section>

      <section className="stack landing-section" aria-labelledby="landing-faq-title">
        <div className="between">
          <div>
            <h2 id="landing-faq-title">{t.landingFaqTitle}</h2>
            <p className="muted">{t.landingFaqText}</p>
          </div>
          <a className="btn outline" href="#/faq">{t.faq}</a>
        </div>
        <div className="landing-faq">
          {faq.map((s) => (
            <details key={s.heading} className="card landing-faq-item">
              <summary>{s.heading}</summary>
              {s.body.map((p) => <p key={p.slice(0, 40)} className="muted">{p}</p>)}
            </details>
          ))}
        </div>
      </section>

      <section className="landing-cta" aria-labelledby="landing-cta-title">
        <div>
          <h2 id="landing-cta-title">{t.landingCtaTitle}</h2>
          <p>{t.landingCtaText}</p>
        </div>
        <div className="row">
          <button type="button" className="btn white" onClick={props.onRegister}>
            {t.createAccount}
          </button>
          <button type="button" className="btn light" onClick={props.onSignIn}>
            {t.signIn}
          </button>
        </div>
      </section>
    </>
  );
}
