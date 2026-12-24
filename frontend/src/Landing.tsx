import { useEffect, useMemo, useRef, useState } from 'react';
import type { Clinic, DoctorCard, Specialization } from './api';
import { specialtyName, type Dict, type Lang } from './i18n';
import { staticPages } from './content';
import { money } from './time';
import { Icon, NextAvailableChip } from './components/ui';
import { DoctorAvatar } from './components/DoctorPhoto';

/**
 * Public landing (calm lavender scene identity, original code), wired to the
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
 * Original WebGL particle heart (original code, Ondel palette only):
 * ~36k particles on desktop / ~15k on mobile in layered depth — heart
 * surface + volume + bright rim + glowing core, a breathing halo behind,
 * long multi-layer tendrils with detached drifting droplets, parallax
 * ambient layers and surface sparkles. A light wave travels through the
 * heart on every double-thump; the pointer leaves a fading particle trail
 * and pressing the heart bursts particles that regroup. White / lavender /
 * violet / blue-grey / deep navy only.
 * Guards: FPS-monitored adaptive quality (particle fraction + DPR step
 * down on weak devices), static frame under prefers-reduced-motion, DPR
 * capped at 1.75, paused offscreen or when the tab is hidden, full
 * GL/listener cleanup on unmount, 2D static fallback without WebGL.
 * The canvas is pointer-events:none, so search/buttons are never blocked.
 */
const HEART_VERTEX_SHADER = `
attribute vec3 aPosition;
attribute vec4 aSeed;
attribute vec4 aParam;
uniform float uTime;
uniform float uPulse;
uniform float uBreath;
uniform vec2 uWave;
uniform vec2 uRot;
uniform vec2 uCenter;
uniform float uScale;
uniform float uAspect;
uniform float uDpr;
uniform float uPointScale;
uniform vec2 uPointer;
uniform float uPointerAmt;
uniform float uPass;
uniform vec3 uTrail[24];
uniform vec4 uBurst;
varying vec4 vColor;

vec3 rotate(vec3 p, vec2 rot) {
  float cy = cos(rot.y); float sy = sin(rot.y);
  p = vec3(p.x * cy + p.z * sy, p.y, -p.x * sy + p.z * cy);
  float cx = cos(rot.x); float sx = sin(rot.x);
  p = vec3(p.x, p.y * cx - p.z * sx, p.y * sx + p.z * cx);
  return p;
}

vec3 heartTransform(vec3 pos, float phase) {
  pos.x *= 1.0 + uPulse * 0.055 + uBreath * 0.016;
  pos.y *= 1.0 + uPulse * 0.075 + uBreath * 0.02;
  pos.z *= 1.0 + uPulse * 0.12 + uBreath * 0.03;
  float wob = sin(uTime * 1.6 + phase * 53.0 + pos.y * 4.5) * 0.008
    + sin(uTime * 2.4 + phase * 29.0) * 0.005;
  pos.xy *= 1.0 + wob;
  pos.y += sin(uTime * 0.85) * 0.016;
  return rotate(pos, uRot);
}

void main() {
  vec3 pos = aPosition;
  float phase = aSeed.x;
  float size = aSeed.y;
  float kind = aSeed.w;
  float twinkle = 0.5 + 0.5 * sin(uTime * (1.1 + fract(phase * 7.0) * 1.8) + phase * 41.0);
  float alpha = 0.5;
  float depthShade = 0.6;
  float glow = 0.0;
  float pointerReact = 1.0;

  if (kind < 0.5 || (kind > 4.5 && kind < 6.5)) {
    // Heart surface/volume (0), bright rim (5), glowing core (6).
    float radial = length(vec2(pos.x, pos.y - 0.12));
    float waveBand = exp(-pow((uWave.x * 1.35 - radial) * 5.0, 2.0)) * uWave.y;
    glow += waveBand;
    pos = heartTransform(pos, phase);
    depthShade = clamp(pos.z * 1.5 + 0.52, 0.0, 1.0);
    float layer = aParam.x;
    float layerAlpha = layer < 0.5 ? 0.55 : (layer < 1.5 ? 0.8 : 1.0);
    alpha = mix(0.34, 0.88, depthShade) * layerAlpha * (0.74 + 0.26 * twinkle);
    size *= mix(0.6, 1.3, depthShade) * (1.0 + uPulse * 0.15);
    if (aParam.y > 0.5) {
      float spark = pow(0.5 + 0.5 * sin(uTime * (2.2 + fract(phase * 11.0) * 3.0) + phase * 97.0), 10.0);
      alpha += spark * 0.55;
      size *= 1.0 + spark * 0.9;
      glow += spark * 0.7;
    }
    alpha += waveBand * 0.45;
    size *= 1.0 + waveBand * 0.55;
    if (kind > 4.5 && kind < 5.5) {
      alpha = 0.34 + 0.5 * depthShade + waveBand * 0.4;
      glow += 0.42 + uPulse * 0.22;
      size *= 1.12;
    }
    if (kind > 5.5) {
      alpha = (0.07 + 0.15 * depthShade) * (0.75 + uPulse * 0.55 + waveBand * 0.5);
      glow += 0.3 + uPulse * 0.3;
      size *= 1.5;
    }
  } else if (kind < 1.5 || (kind > 6.5 && kind < 7.5)) {
    // Tendrils: thick main strands (1) and many fine strands (7).
    float fine = kind > 6.5 ? 1.0 : 0.0;
    float s = aParam.x;
    float strand = aParam.y;
    float flow = uTime * (1.5 + fine * 0.55) - s * (7.5 + fine * 3.0) + strand;
    pos.x += sin(flow) * (0.015 + s * (0.13 + fine * 0.07)) * aParam.w
      + sin(uTime * 0.65 + strand) * 0.04 * s
      + sin(flow * 2.3) * 0.02 * s * fine;
    pos.y -= s * aParam.z * (1.0 + uPulse * 0.04);
    pos.y += sin(uTime * 0.85) * 0.016 * (1.0 - s);
    pos.z += cos(flow * 0.8) * 0.06 * s;
    pos = rotate(pos, uRot * 0.55);
    depthShade = clamp(pos.z * 1.5 + 0.5, 0.0, 1.0);
    float bead = 0.72 + 0.28 * sin(flow * 1.7);
    alpha = pow(1.0 - s, 1.05) * (fine > 0.5 ? 0.55 : 0.92) * bead;
    size *= (1.0 - s * 0.5) * mix(0.7, 1.18, depthShade);
    glow += pow(max(0.0, sin(flow * 1.7)), 6.0) * 0.35 * (1.0 - s);
  } else if (kind < 2.5) {
    // Ambient parallax layers (aParam.y = layer depth).
    pos.x += sin(uTime * 0.11 * aParam.x + phase * 47.0) * 0.09
      + uPointer.x * aParam.y * 0.07 * uPointerAmt;
    pos.y += cos(uTime * 0.09 * aParam.x + phase * 33.0) * 0.07
      + sin(uTime * 0.05 + phase * 19.0) * 0.035
      + uPointer.y * aParam.y * 0.05 * uPointerAmt;
    alpha = (0.06 + 0.22 * twinkle) * (0.55 + aParam.y * 0.45);
    size *= (0.75 + 0.5 * twinkle) * (0.7 + aParam.y * 0.5);
    pointerReact = 0.35;
  } else if (kind < 3.5) {
    // Twinkling sparkles with parallax.
    pos.x += sin(uTime * 0.07 + phase * 61.0) * 0.05
      + uPointer.x * aParam.y * 0.09 * uPointerAmt;
    pos.y += cos(uTime * 0.06 + phase * 43.0) * 0.05
      + uPointer.y * aParam.y * 0.06 * uPointerAmt;
    alpha = 0.04 + pow(twinkle, 6.0) * 0.9;
    size *= 0.7 + pow(twinkle, 3.0) * 1.25;
    glow += pow(twinkle, 6.0) * 0.6;
    pointerReact = 0.35;
  } else if (kind < 4.5) {
    // Breathing halo behind the heart (glow pass only).
    float haloScale = 1.0 + uPulse * 0.07 + uBreath * 0.05;
    pos.xy *= haloScale;
    pos.y += sin(uTime * 0.85) * 0.016;
    alpha = uPass < 0.5 ? (0.02 + uPulse * 0.015) * (0.6 + 0.4 * twinkle) : 0.0;
    size *= 1.0 + uPulse * 0.12;
    glow += 0.35;
    pointerReact = 0.0;
  } else if (kind < 8.5) {
    // Droplets that detach from tendrils, sink and fade, looping.
    float cycle = fract(uTime * aParam.w + phase);
    float s = aParam.x + cycle * 0.85;
    float strand = aParam.y;
    float flow = uTime * 1.5 - s * 7.5 + strand;
    pos.x += sin(flow) * (0.03 + s * 0.14) * aParam.z;
    pos.y -= s * 1.15;
    pos.z += cos(flow * 0.8) * 0.06 * s;
    pos = rotate(pos, uRot * 0.55);
    depthShade = clamp(pos.z * 1.5 + 0.5, 0.0, 1.0);
    alpha = sin(cycle * 3.14159) * 0.75;
    size *= (1.0 - cycle * 0.45) * mix(0.75, 1.15, depthShade);
    glow += 0.25;
  } else if (kind < 9.5) {
    // Pointer trail pool: each particle belongs to a trail slot.
    vec3 trail = vec3(0.0);
    for (int i = 0; i < 24; i++) {
      if (float(i) == aParam.x) trail = uTrail[i];
    }
    float strength = trail.z;
    pos = vec3(trail.xy + aPosition.xy * (1.7 - strength) * aParam.y, 0.0);
    alpha = strength * strength * 0.85;
    size *= 0.6 + strength * 0.9;
    glow += strength * 0.55;
    pointerReact = 0.0;
  } else {
    // Press burst pool: fly out, then spring back and regroup.
    float age = max(uBurst.z - aParam.w, 0.0);
    float live = step(0.001, uBurst.w) * step(aParam.w, uBurst.z);
    float spread = sin(min(age * 2.4, 3.14159)) * exp(-age * 0.85);
    vec3 offset = aParam.xyz * spread;
    offset.y -= 0.1 * age * age * exp(-age * 1.2);
    pos = vec3(uBurst.xy, 0.0) + offset + aPosition * 0.03;
    pos = rotate(pos, uRot * 0.4);
    alpha = live * exp(-age * 1.15) * 0.95;
    size *= 0.8 + exp(-age * 1.4) * 0.9;
    glow += live * exp(-age * 1.6) * 0.8;
    pointerReact = 0.0;
  }

  float persp = 2.7 / (2.7 - pos.z);
  vec2 local = pos.xy * persp;

  // Pointer proximity: gentle displacement plus glow.
  vec2 delta = local - uPointer;
  float dist = length(delta);
  float nearAmt = (1.0 - smoothstep(0.0, 0.55, dist)) * uPointerAmt * pointerReact;
  local += (delta / max(dist, 0.0001)) * nearAmt * 0.085;
  alpha += nearAmt * 0.28;
  size *= 1.0 + nearAmt * 0.6;
  glow += nearAmt * 0.4;

  vec2 ndc = uCenter + vec2(local.x * uScale / uAspect, local.y * uScale);
  gl_Position = vec4(ndc, 0.0, 1.0);

  float passSize = uPass < 0.5 ? 3.2 : 1.0;
  float passAlpha = uPass < 0.5 ? 0.09 : 1.0;
  if (kind > 3.5 && kind < 4.5) { passSize = 1.0; passAlpha = 1.0; }
  gl_PointSize = clamp(size * uPointScale * uDpr * persp * passSize, 1.0, 150.0);

  vec3 navy = vec3(0.06, 0.11, 0.22);
  vec3 violet = vec3(0.38, 0.31, 0.64);
  vec3 lavender = vec3(0.66, 0.58, 0.87);
  vec3 blueGrey = vec3(0.55, 0.62, 0.76);
  float m = aSeed.z;
  vec3 col = m < 0.34
    ? mix(navy, violet, m / 0.34)
    : (m < 0.68 ? mix(violet, lavender, (m - 0.34) / 0.34)
      : mix(lavender, vec3(1.0), (m - 0.68) / 0.32));
  col = mix(col, blueGrey, fract(phase * 13.0) * 0.3);
  if (kind < 6.5) {
    // Richer gradient: navy at the tip, lavender at the lobes, depth tint.
    float heightMix = clamp(aPosition.y * 0.75 + 0.42, 0.0, 1.0);
    col = mix(mix(navy, violet, 0.55), col, 0.35 + heightMix * 0.65);
    col = mix(col, lavender, depthShade * 0.22);
    col = mix(col, violet, (1.0 - depthShade) * 0.18);
  }
  col = mix(col, vec3(1.0), clamp(glow, 0.0, 1.0) * 0.38);
  vColor = vec4(col, clamp(alpha, 0.0, 0.96) * passAlpha);
}
`;

const HEART_FRAGMENT_SHADER = `
precision mediump float;
varying vec4 vColor;
void main() {
  vec2 uv = gl_PointCoord - 0.5;
  float d = length(uv) * 2.0;
  float fall = 1.0 - smoothstep(0.1, 1.0, d);
  float core = 1.0 - smoothstep(0.0, 0.5, d);
  float alpha = vColor.a * (fall * 0.7 + core * 0.52);
  if (alpha < 0.003) discard;
  gl_FragColor = vec4(vColor.rgb, alpha);
}
`;

type ParticleTier = 'desktop' | 'tablet' | 'mobile';

interface ParticleField {
  data: Float32Array;
  backgroundCount: number;
  totalCount: number;
}

/**
 * Deterministic particle field, 11 floats per particle. Background layers
 * (halo/ambient/sparkle) come first and always draw; the main field is
 * shuffled so adaptive quality can draw a prefix fraction without losing
 * any layer's composition.
 */
function buildParticleField(tier: ParticleTier): ParticleField {
  let seedState = 987654321;
  const rand = () => {
    seedState |= 0; seedState = (seedState + 0x6D2B79F5) | 0;
    let t = Math.imul(seedState ^ (seedState >>> 15), 1 | seedState);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  const background: number[] = [];
  const main: number[] = [];
  const push = (rows: number[], x: number, y: number, z: number, size: number,
    kind: number, p0 = 0, p1 = 0, p2 = 0, p3 = 0) => {
    // Colour mix biased per kind so layers read lavender/violet/navy
    // against the pale scene instead of washing out white.
    const mix = kind === 0 || kind === 5 ? 0.02 + 0.6 * Math.pow(rand(), 1.3)
      : kind === 6 ? 0.05 + 0.32 * rand()
        : kind === 1 || kind === 7 || kind === 8 ? 0.02 + 0.44 * rand()
          : kind === 4 ? 0.3 + 0.45 * rand()
            : kind === 9 || kind === 10 ? 0.25 + 0.65 * rand()
              : kind === 2 ? 0.2 + 0.72 * rand()
                : 0.5 + 0.5 * rand();
    rows.push(x, y, z, rand(), size, mix, kind, p0, p1, p2, p3);
  };

  const counts = tier === 'desktop'
    ? {
      ambient: 1300, sparkle: 750, halo: 300,
      mainStrands: 18, mainPer: 270, fineStrands: 40, finePer: 150, detached: 1300,
      surface: 8500, volume: 5800, rim: 3000, core: 2400, trailPer: 36, burst: 1000,
    }
    : tier === 'tablet'
      ? {
        ambient: 950, sparkle: 600, halo: 240,
        mainStrands: 15, mainPer: 220, fineStrands: 34, finePer: 120, detached: 950,
        surface: 6200, volume: 4200, rim: 2200, core: 1700, trailPer: 27, burst: 800,
      }
      : {
        ambient: 650, sparkle: 420, halo: 180,
        mainStrands: 12, mainPer: 160, fineStrands: 26, finePer: 85, detached: 650,
        surface: 3600, volume: 2400, rim: 1300, core: 1050, trailPer: 18, burst: 550,
      };

  // Halo disc behind the heart, then ambient parallax + sparkles.
  for (let i = 0; i < counts.halo; i += 1) {
    const angle = rand() * Math.PI * 2;
    const radius = Math.sqrt(rand()) * 1.38;
    push(background, Math.cos(angle) * radius, 0.1 + Math.sin(angle) * radius * 0.94,
      -0.85, 15 + rand() * 24, 4);
  }
  for (let i = 0; i < counts.ambient; i += 1) {
    const layer = rand();
    push(background, (rand() * 2 - 1) * 2.6, (rand() * 2 - 1) * 1.6,
      -1.1 + layer * 1.5, 1.0 + rand() * 2.3, 2, 0.6 + rand() * 0.9, layer);
  }
  for (let i = 0; i < counts.sparkle; i += 1) {
    push(background, (rand() * 2 - 1) * 2.4, (rand() * 2 - 1) * 1.5,
      rand() * 1.2 - 0.85, 0.9 + rand() * 1.6, 3, 0, rand());
  }

  // Tendrils rooted along the heart's lower contour: main + fine layers.
  const addStrands = (strands: number, per: number, kind: number,
    minLen: number, lenRange: number, minSize: number, sizeRange: number) => {
    for (let strand = 0; strand < strands; strand += 1) {
      const spread = strands === 1 ? 0 : strand / (strands - 1) - 0.5;
      const originX = spread * (kind === 1 ? 0.94 : 1.24);
      const originY = -0.5 - 0.4 * Math.max(0, 1 - (originX / 0.55) ** 2);
      const strandPhase = rand() * Math.PI * 2;
      const length = minLen + rand() * lenRange;
      const sway = 0.75 + rand() * 0.65;
      for (let i = 0; i < per; i += 1) {
        const s = i / (per - 1);
        push(main, originX + (rand() - 0.5) * 0.022, originY + (rand() - 0.5) * 0.022,
          (rand() - 0.5) * 0.34, minSize + rand() * sizeRange, kind,
          s, strandPhase, length, sway);
      }
    }
  };
  addStrands(counts.mainStrands, counts.mainPer, 1, 0.95, 0.55, 2.1, 1.8);
  addStrands(counts.fineStrands, counts.finePer, 7, 0.8, 0.9, 1.15, 1.1);

  // Detached droplets sinking away from the tendril roots.
  for (let i = 0; i < counts.detached; i += 1) {
    const originX = (rand() * 2 - 1) * 0.58;
    const originY = -0.55 - 0.38 * Math.max(0, 1 - (originX / 0.55) ** 2);
    push(main, originX, originY, (rand() - 0.5) * 0.3, 1.5 + rand() * 1.7, 8,
      rand() * 0.35, rand() * Math.PI * 2, 0.8 + rand() * 0.6, 0.05 + rand() * 0.09);
  }

  // Heart layers on the parametric outline: surface shell, filled volume,
  // bright rim on the silhouette, glowing inner core.
  const heartPoint = (t: number) => ({
    x: 16 * Math.pow(Math.sin(t), 3),
    y: 13 * Math.cos(t) - 5 * Math.cos(2 * t) - 2 * Math.cos(3 * t) - Math.cos(4 * t),
  });
  const addHeartLayer = (count: number, kind: number,
    radius: () => number, zOf: (r: number) => number,
    minSize: number, sizeRange: number) => {
    for (let i = 0; i < count; i += 1) {
      const edge = heartPoint(rand() * Math.PI * 2);
      const r = radius();
      const z = zOf(r);
      const x = (edge.x / 16) * r + (rand() - 0.5) * 0.045;
      const y = (2 + (edge.y - 2) * r) / 16 + 0.15 + (rand() - 0.5) * 0.04;
      const layer = z > 0.14 ? 2 : z < -0.14 ? 0 : 1;
      const sparkle = rand() < 0.14 ? 1 : 0;
      const bokeh = kind === 0 && rand() < 0.04;
      const size = bokeh ? 4.8 + rand() * 2.0 : minSize + rand() * sizeRange;
      push(main, x, y, z, size, kind, layer, sparkle, r, 0);
    }
  };
  const puff = (r: number) => 0.47 * Math.sqrt(Math.max(0, 1 - r * r));
  addHeartLayer(counts.surface, 0,
    () => 0.76 + 0.24 * Math.pow(rand(), 0.6),
    (r) => (rand() < 0.5 ? -1 : 1) * puff(r) * (0.8 + rand() * 0.2), 1.5, 1.7);
  addHeartLayer(counts.volume, 0,
    () => Math.pow(rand(), 0.62) * 0.94,
    (r) => (rand() * 2 - 1) * puff(r) * 0.92, 1.3, 1.4);
  addHeartLayer(counts.rim, 5,
    () => 0.985 + rand() * 0.035,
    () => (rand() - 0.5) * 0.36, 1.9, 1.9);
  addHeartLayer(counts.core, 6,
    () => Math.pow(rand(), 0.7) * 0.52,
    (r) => (rand() * 2 - 1) * puff(r) * 0.7, 2.8, 3.0);

  // Pointer-trail pool (24 slots) and press-burst pool.
  for (let slot = 0; slot < 24; slot += 1) {
    for (let i = 0; i < counts.trailPer; i += 1) {
      const angle = rand() * Math.PI * 2;
      const radius = Math.sqrt(rand()) * 0.055;
      push(main, Math.cos(angle) * radius, Math.sin(angle) * radius, 0,
        1.2 + rand() * 1.7, 9, slot, 0.7 + rand() * 0.9);
    }
  }
  for (let i = 0; i < counts.burst; i += 1) {
    const theta = rand() * Math.PI * 2;
    const phi = Math.acos(rand() * 2 - 1);
    const speed = 0.4 + rand() * 0.75;
    push(main, (rand() - 0.5) * 0.1, (rand() - 0.5) * 0.1, 0,
      1.4 + rand() * 1.9, 10,
      Math.sin(phi) * Math.cos(theta) * speed,
      Math.cos(phi) * speed * 0.9 + 0.12,
      Math.sin(phi) * Math.sin(theta) * speed * 0.6,
      rand() * 0.12);
  }

  // Shuffle the main field so a drawn prefix keeps every layer's mix.
  const stride = 11;
  const mainCount = main.length / stride;
  for (let i = mainCount - 1; i > 0; i -= 1) {
    const j = Math.floor(rand() * (i + 1));
    if (i !== j) {
      for (let k = 0; k < stride; k += 1) {
        const tmp = main[i * stride + k];
        main[i * stride + k] = main[j * stride + k];
        main[j * stride + k] = tmp;
      }
    }
  }

  const data = new Float32Array(background.length + main.length);
  data.set(background, 0);
  data.set(main, background.length);
  return {
    data,
    backgroundCount: background.length / stride,
    totalCount: data.length / stride,
  };
}

/** Static 2D heart used only when WebGL is unavailable. */
function StaticHeartFallback() {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  useEffect(() => {
    const canvas = canvasRef.current;
    const ctx = canvas?.getContext('2d');
    if (!canvas || !ctx) return undefined;
    const draw = () => {
      const rect = canvas.getBoundingClientRect();
      const dpr = Math.min(window.devicePixelRatio || 1, 1.75);
      canvas.width = Math.max(1, Math.round(rect.width * dpr));
      canvas.height = Math.max(1, Math.round(rect.height * dpr));
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      ctx.clearRect(0, 0, rect.width, rect.height);
      const small = rect.width < 640;
      const rtl = document.documentElement.dir === 'rtl';
      const cx = small ? rect.width * 0.5 : rect.width * (rtl ? 0.24 : 0.76);
      const cy = small ? rect.height * 0.78 : rect.height * 0.42;
      const scale = small ? rect.width * 0.023 : Math.min(rect.width, rect.height) * 0.02;
      const palette = ['255,255,255', '196,181,232', '148,163,196', '124,110,180', '27,58,95'];
      let s = 1234567;
      const rand = () => { s = (s * 1103515245 + 12345) % 2147483648; return s / 2147483648; };
      for (let i = 0; i < 1400; i += 1) {
        const t = rand() * Math.PI * 2;
        const ex = 16 * Math.pow(Math.sin(t), 3);
        const ey = 13 * Math.cos(t) - 5 * Math.cos(2 * t) - 2 * Math.cos(3 * t) - Math.cos(4 * t);
        const fill = i % 20 < 11 ? 0.97 + rand() * 0.05 : Math.sqrt(rand()) * 0.9;
        const px = cx + ex * fill * scale;
        const py = cy - (2 + (ey - 2) * fill) * scale;
        ctx.fillStyle = `rgba(${palette[i % palette.length]},${0.35 + rand() * 0.55})`;
        ctx.beginPath();
        ctx.arc(px, py, 1 + rand() * 2.2, 0, Math.PI * 2);
        ctx.fill();
      }
    };
    draw();
    window.addEventListener('resize', draw);
    return () => window.removeEventListener('resize', draw);
  }, []);
  return <canvas ref={canvasRef} className="landing-particles" aria-hidden="true" />;
}

const QUALITY_FRACTIONS = [1, 0.78, 0.58, 0.4, 0.26];
const QUALITY_DPR_CAPS = [1.75, 1.6, 1.4, 1.2, 1];

function BreathingParticles() {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const reduced = usePrefersReducedMotion();
  const [fallback, setFallback] = useState(false);

  useEffect(() => {
    if (fallback) return undefined;
    const canvas = canvasRef.current;
    if (!canvas) return undefined;
    const gl = canvas.getContext('webgl', {
      alpha: true, antialias: false, depth: false, stencil: false,
      powerPreference: 'high-performance',
    }) as WebGLRenderingContext | null;
    if (!gl) { setFallback(true); return undefined; }

    const compile = (type: number, source: string) => {
      const shader = gl.createShader(type);
      if (!shader) return null;
      gl.shaderSource(shader, source);
      gl.compileShader(shader);
      if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) {
        gl.deleteShader(shader);
        return null;
      }
      return shader;
    };
    const vertexShader = compile(gl.VERTEX_SHADER, HEART_VERTEX_SHADER);
    const fragmentShader = compile(gl.FRAGMENT_SHADER, HEART_FRAGMENT_SHADER);
    const program = gl.createProgram();
    if (!vertexShader || !fragmentShader || !program) { setFallback(true); return undefined; }
    gl.attachShader(program, vertexShader);
    gl.attachShader(program, fragmentShader);
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) { setFallback(true); return undefined; }
    gl.useProgram(program);

    const uniform = (name: string) => gl.getUniformLocation(program, name);
    const u = {
      time: uniform('uTime'), pulse: uniform('uPulse'), breath: uniform('uBreath'),
      wave: uniform('uWave'), rot: uniform('uRot'), center: uniform('uCenter'),
      scale: uniform('uScale'), aspect: uniform('uAspect'), dpr: uniform('uDpr'),
      pointScale: uniform('uPointScale'), pointer: uniform('uPointer'),
      pointerAmt: uniform('uPointerAmt'), pass: uniform('uPass'),
      trail: uniform('uTrail[0]'), burst: uniform('uBurst'),
    };
    const attribs = [
      { loc: gl.getAttribLocation(program, 'aPosition'), size: 3, offset: 0 },
      { loc: gl.getAttribLocation(program, 'aSeed'), size: 4, offset: 3 },
      { loc: gl.getAttribLocation(program, 'aParam'), size: 4, offset: 7 },
    ];

    let buffer: WebGLBuffer | null = null;
    let backgroundCount = 0;
    let totalCount = 0;
    let tier: ParticleTier | null = null;
    let width = 1;
    let height = 1;
    let currentDpr = 1;
    let raf = 0;
    let running = false;
    let visible = true;
    const pointer = { x: 0, y: 0, tx: 0, ty: 0, amt: 0, targetAmt: 0 };
    const rot = { x: 0, y: 0 };
    const trailData = new Float32Array(24 * 3);
    let trailIndex = 0;
    let lastTrailAt = 0;
    let lastTrailPx = { x: -999, y: -999 };
    const burst = { x: 0, y: 0, start: -10000 };

    // Adaptive quality: step particle fraction + DPR down if FPS sags.
    let qualityLevel = 0;
    let fpsWindowStart = 0;
    let fpsFrames = 0;
    let lastFrameAt = 0;
    let qualityCooldownUntil = 0;
    let lastTickAt = 0;

    const uploadField = (nextTier: ParticleTier) => {
      const field = buildParticleField(nextTier);
      if (buffer) gl.deleteBuffer(buffer);
      buffer = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
      gl.bufferData(gl.ARRAY_BUFFER, field.data, gl.STATIC_DRAW);
      backgroundCount = field.backgroundCount;
      totalCount = field.totalCount;
      tier = nextTier;
      for (const a of attribs) {
        gl.enableVertexAttribArray(a.loc);
        gl.vertexAttribPointer(a.loc, a.size, gl.FLOAT, false, 11 * 4, a.offset * 4);
      }
    };

    const resize = () => {
      const rect = canvas.getBoundingClientRect();
      width = Math.max(1, rect.width);
      height = Math.max(1, rect.height);
      currentDpr = Math.min(window.devicePixelRatio || 1, QUALITY_DPR_CAPS[qualityLevel]);
      canvas.width = Math.round(width * currentDpr);
      canvas.height = Math.round(height * currentDpr);
      gl.viewport(0, 0, canvas.width, canvas.height);
      const nextTier: ParticleTier = width < 640 ? 'mobile' : width < 1024 ? 'tablet' : 'desktop';
      if (nextTier !== tier) uploadField(nextTier);
    };

    const geometry = () => {
      const small = width < 640;
      const rtl = document.documentElement.dir === 'rtl';
      const cxPx = small ? width * 0.5 : width * (rtl ? 0.24 : 0.76);
      const cyPx = small ? height * 0.78 : height * 0.42;
      const halfPx = small ? width * 0.37 : Math.min(width, height) * 0.335;
      return { cxPx, cyPx, halfPx };
    };

    // Double-thump heartbeat, one cycle every 1.6 seconds.
    const beat = (now: number) => {
      const phase = (now % 1600) / 1600;
      const thump = (centre: number, band: number) =>
        Math.exp(-((phase - centre) ** 2) / band);
      return Math.min(1, thump(0.12, 0.004) + 0.62 * thump(0.32, 0.006));
    };
    // Light wave travelling outward through the heart after each thump.
    const wave = (now: number): [number, number] => {
      const phase = (now % 1600) / 1600;
      const first = (phase - 0.12 + 1) % 1;
      const second = (phase - 0.32 + 1) % 1;
      if (first < 0.42) return [first / 0.42, 1 - first / 0.42];
      if (second < 0.42) return [second / 0.42, 0.62 * (1 - second / 0.42)];
      return [1, 0];
    };

    const draw = (now: number) => {
      const { cxPx, cyPx, halfPx } = geometry();
      gl.clearColor(0, 0, 0, 0);
      gl.clear(gl.COLOR_BUFFER_BIT);
      gl.enable(gl.BLEND);
      gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
      gl.disable(gl.DEPTH_TEST);
      gl.uniform1f(u.time, now / 1000);
      gl.uniform1f(u.pulse, reduced ? 0.25 : beat(now));
      gl.uniform1f(u.breath, reduced ? 0 : 0.5 + 0.5 * Math.sin((now / 8000) * Math.PI * 2));
      const [waveProgress, waveAmp] = reduced ? [0.45, 0.35] : wave(now);
      gl.uniform2f(u.wave, waveProgress, waveAmp);
      gl.uniform2f(u.rot, rot.x, rot.y);
      gl.uniform2f(u.center, (cxPx / width) * 2 - 1, 1 - (cyPx / height) * 2);
      gl.uniform1f(u.scale, (halfPx * 2) / height);
      gl.uniform1f(u.aspect, width / height);
      gl.uniform1f(u.dpr, currentDpr);
      const pointScale = Math.min(1.5, Math.max(0.7, height / 760)) * (width < 640 ? 0.85 : 1);
      gl.uniform1f(u.pointScale, pointScale);
      gl.uniform2f(u.pointer, pointer.x, pointer.y);
      gl.uniform1f(u.pointerAmt, pointer.amt);
      gl.uniform3fv(u.trail, trailData);
      const burstAge = (now - burst.start) / 1000;
      gl.uniform4f(u.burst, burst.x, burst.y, burstAge, burstAge < 2.4 ? 1 : 0);
      const mainCount = totalCount - backgroundCount;
      const drawCount = backgroundCount
        + Math.floor(mainCount * QUALITY_FRACTIONS[qualityLevel]);
      gl.uniform1f(u.pass, 0);
      gl.drawArrays(gl.POINTS, 0, drawCount);
      gl.uniform1f(u.pass, 1);
      gl.drawArrays(gl.POINTS, 0, drawCount);
    };

    const adaptQuality = (now: number) => {
      if (lastFrameAt > 0 && now - lastFrameAt < 250) {
        if (fpsWindowStart === 0) fpsWindowStart = now;
        fpsFrames += 1;
        const elapsed = now - fpsWindowStart;
        if (elapsed >= 1200 && now > qualityCooldownUntil) {
          const fps = (fpsFrames * 1000) / elapsed;
          if (fps < 42 && qualityLevel < QUALITY_FRACTIONS.length - 1) {
            qualityLevel = Math.min(
              QUALITY_FRACTIONS.length - 1, qualityLevel + (fps < 24 ? 2 : 1));
            qualityCooldownUntil = now + 1800;
            resize();
          }
          fpsWindowStart = now;
          fpsFrames = 0;
        }
      } else {
        fpsWindowStart = now;
        fpsFrames = 0;
      }
      lastFrameAt = now;
    };

    const tick = (now: number) => {
      if (!running) return;
      adaptQuality(now);
      const dt = Math.min(64, Math.max(1, now - (lastTickAt || now)));
      lastTickAt = now;
      const decay = Math.exp(-dt / 620);
      for (let i = 0; i < 24; i += 1) trailData[i * 3 + 2] *= decay;
      pointer.x += (pointer.tx - pointer.x) * 0.06;
      pointer.y += (pointer.ty - pointer.y) * 0.06;
      pointer.amt += (pointer.targetAmt - pointer.amt) * 0.05;
      const swayY = Math.sin(now / 2800) * 0.17;
      const swayX = Math.sin(now / 3700) * 0.06;
      const targetRotY = swayY + pointer.x * 0.3 * pointer.amt;
      const targetRotX = swayX - pointer.y * 0.16 * pointer.amt;
      rot.y += (targetRotY - rot.y) * 0.045;
      rot.x += (targetRotX - rot.x) * 0.045;
      draw(now);
      raf = window.requestAnimationFrame(tick);
    };
    const start = () => {
      if (running || reduced) return;
      running = true;
      lastFrameAt = 0;
      fpsWindowStart = 0;
      fpsFrames = 0;
      qualityCooldownUntil = performance.now() + 2500;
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
    if (reduced) draw(1400);
    else syncPlayback();

    const onResize = () => {
      resize();
      if (reduced) draw(1400);
    };
    const onVisibility = () => syncPlayback();
    const onPointerMove = (event: PointerEvent) => {
      const rect = canvas.getBoundingClientRect();
      const { cxPx, cyPx, halfPx } = geometry();
      const px = event.clientX - rect.left;
      const py = event.clientY - rect.top;
      pointer.tx = (px - cxPx) / halfPx;
      pointer.ty = -(py - cyPx) / halfPx;
      pointer.targetAmt = 1;
      if (reduced) return;
      const inside = px >= 0 && px <= rect.width && py >= 0 && py <= rect.height;
      const moved = Math.hypot(px - lastTrailPx.x, py - lastTrailPx.y);
      const now = performance.now();
      if (inside && (moved > 16 || now - lastTrailAt > 70)) {
        trailData[trailIndex * 3] = pointer.tx;
        trailData[trailIndex * 3 + 1] = pointer.ty;
        trailData[trailIndex * 3 + 2] = 1;
        trailIndex = (trailIndex + 1) % 24;
        lastTrailAt = now;
        lastTrailPx = { x: px, y: py };
      }
    };
    const onPointerDown = (event: PointerEvent) => {
      if (reduced) return;
      const target = event.target as HTMLElement | null;
      if (target?.closest('button, input, select, textarea, a, label, summary')) return;
      const rect = canvas.getBoundingClientRect();
      const { cxPx, cyPx, halfPx } = geometry();
      const px = event.clientX - rect.left;
      const py = event.clientY - rect.top;
      if (Math.hypot(px - cxPx, py - cyPx) > halfPx * 1.3) return;
      burst.x = (px - cxPx) / halfPx;
      burst.y = -(py - cyPx) / halfPx;
      burst.start = performance.now();
    };
    const onPointerLeave = () => { pointer.targetAmt = 0; };
    window.addEventListener('resize', onResize);
    window.addEventListener('pointermove', onPointerMove, { passive: true });
    window.addEventListener('pointerdown', onPointerDown, { passive: true });
    document.addEventListener('pointerleave', onPointerLeave);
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
      window.removeEventListener('pointermove', onPointerMove);
      window.removeEventListener('pointerdown', onPointerDown);
      document.removeEventListener('pointerleave', onPointerLeave);
      document.removeEventListener('visibilitychange', onVisibility);
      if (buffer) gl.deleteBuffer(buffer);
      gl.deleteProgram(program);
      gl.deleteShader(vertexShader);
      gl.deleteShader(fragmentShader);
    };
  }, [reduced, fallback]);

  if (fallback) return <StaticHeartFallback />;
  return <canvas ref={canvasRef} className="landing-particles" aria-hidden="true" />;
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

/**
 * Unified doctor-card chips. A rating of exactly 0 with real reviews is a
 * real rating and must render as 0.0; only a missing rating or zero reviews
 * means a new profile.
 */
function RatingChip({ t, rating, reviewCount }: {
  t: Dict;
  rating: number | null;
  reviewCount: number;
}) {
  if (rating == null || reviewCount <= 0) {
    return (
      <span className="rating-chip rating is-new">
        <Icon name="star" size={15} /> {t.newProfile}
      </span>
    );
  }
  return (
    <span className="rating-chip rating"
      aria-label={`${rating.toFixed(1)} / 5 · ${reviewCount} ${t.reviews}`}>
      <Icon name="star" size={15} /> {rating.toFixed(1)}
      <small>({reviewCount} {t.reviews})</small>
    </span>
  );
}

function PriceChip({ t, price, sub }: { t: Dict; price: number; sub: string }) {
  return (
    <div className="price-chip price">
      {money(price, t)}
      <small>{sub}</small>
    </div>
  );
}

function SectionHead({ id, title, text, children }: {
  id: string;
  title: string;
  text: string;
  children?: React.ReactNode;
}) {
  return (
    <div className="section-head between">
      <div className="section-head-text">
        <h2 id={id}>{title}</h2>
        <p className="muted">{text}</p>
      </div>
      {children}
    </div>
  );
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
        <BreathingParticles />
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
                <div className="landing-stat">
                  <dt><Icon name="doctor" size={20} /> {uniqueDoctors}</dt>
                  <dd>{t.landingStatDoctors}</dd>
                </div>
                <div className="landing-stat">
                  <dt><Icon name="clinic" size={20} /> {clinics.length}</dt>
                  <dd>{t.landingStatClinics}</dd>
                </div>
                <div className="landing-stat">
                  <dt><Icon name="heart" size={20} /> {specs.length}</dt>
                  <dd>{t.landingStatSpecialties}</dd>
                </div>
              </dl>
            )}
            <ul className="trust-row">
              <li className="trust-item">
                <span className="trust-icon"><Icon name="calendar" size={17} /></span>
                {t.bookNow}
              </li>
              <li className="trust-item">
                <span className="trust-icon"><Icon name="wallet" size={17} /></span>
                {t.payAtClinic}
              </li>
              <li className="trust-item">
                <span className="trust-icon"><Icon name="queue" size={17} /></span>
                {t.landingStep3Title}
              </li>
            </ul>
          </div>
          {spotlight && (
            <article className="landing-spotlight doctor-card" aria-label={spotlight.doctorName}>
              <div className="doctor-card-top row">
                <DoctorAvatar name={spotlight.doctorName} photoUrl={spotlight.photoUrl} />
                <div className="doctor-card-head">
                  <h2>
                    <a className="plain-link" href={`#/doctor/${spotlight.doctorId}`}>
                      {spotlight.doctorName}
                    </a>
                  </h2>
                  <div className="specialty">{specialtyName(spotlight.specialty, lang)}</div>
                  <RatingChip t={t} rating={spotlight.rating}
                    reviewCount={spotlight.reviewCount} />
                </div>
              </div>
              <div className="row">
                <NextAvailableChip t={t} lang={lang} iso={spotlight.nextAvailableAt} />
              </div>
              <div className="doctor-card-foot between">
                <PriceChip t={t} price={spotlight.price} sub={spotlight.clinicName} />
                <button type="button" className="btn" onClick={() => props.onBook(spotlight)}>
                  {t.bookNow}
                </button>
              </div>
            </article>
          )}
        </div>
      </section>

      <section className="stack landing-section" aria-labelledby="landing-specs-title">
        <SectionHead id="landing-specs-title" title={t.landingSpecialtiesTitle}
          text={t.landingSpecialtiesText}>
          {specs.length > 3 && (
            <div className="row landing-slider-nav">
              <button type="button" className="btn outline small"
                aria-label={t.landingSliderPrev} onClick={() => slide(-1)}>‹</button>
              <button type="button" className="btn outline small"
                aria-label={t.landingSliderNext} onClick={() => slide(1)}>›</button>
            </div>
          )}
        </SectionHead>
        {specs.length === 0 ? (
          <div className="card empty empty-state">
            <Icon name="search" size={42} />
            <p>{t.landingNoSpecialties}</p>
          </div>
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
        <SectionHead id="landing-featured-title" title={t.landingFeaturedTitle}
          text={t.landingFeaturedText}>
          <button type="button" className="btn outline" onClick={props.onBrowseAll}>
            {t.landingBrowseAll}
          </button>
        </SectionHead>
        {featured.length === 0 ? (
          <div className="card empty empty-state">
            <Icon name="doctor" size={42} />
            <h3>{t.noDoctors}</h3>
            <p>{t.landingNoDoctorsYet}</p>
          </div>
        ) : (
          <div className="grid">
            {featured.map((d) => (
              <article key={`${d.doctorId}-${d.clinicId}`}
                className="card doctor doctor-card landing-doctor-card">
                <div className="doctor-card-top row">
                  <DoctorAvatar name={d.doctorName} photoUrl={d.photoUrl} />
                  <div className="doctor-card-head">
                    <h3><a className="plain-link" href={`#/doctor/${d.doctorId}`}>{d.doctorName}</a></h3>
                    <div className="specialty">{specialtyName(d.specialty, lang)}</div>
                    <RatingChip t={t} rating={d.rating} reviewCount={d.reviewCount} />
                  </div>
                </div>
                {d.subtitle && <div className="info">{d.subtitle}</div>}
                <div className="doctor-card-clinic">
                  <strong><Icon name="clinic" size={16} />{' '}
                    <a className="plain-link" href={`#/clinic/${d.clinicId}`}>{d.clinicName}</a>
                  </strong>
                  <div className="muted">
                    <Icon name="pin" size={14} /> {d.clinicAddress}
                  </div>
                </div>
                <div className="row">
                  <NextAvailableChip t={t} lang={lang} iso={d.nextAvailableAt} />
                </div>
                <div className="doctor-card-foot between">
                  <PriceChip t={t} price={d.price}
                    sub={`${d.durationMinutes} ${t.minutes} · ${t.consultation}`} />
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
        <SectionHead id="landing-how-title" title={t.landingHowTitle}
          text={t.landingHowText} />
        <ol className="landing-steps">
          {steps.map((s, i) => (
            <li key={s.title} className="card landing-step step-card">
              <span className="landing-step-num" aria-hidden="true">{i + 1}</span>
              <span className="stat-icon landing-step-icon">
                <Icon name={s.icon} size={22} />
              </span>
              <h3>{s.title}</h3>
              <p className="muted">{s.text}</p>
            </li>
          ))}
        </ol>
      </section>

      <section className="landing-queue-band" aria-labelledby="landing-queue-title">
        <div className="section-head-text queue-band-head">
          <div className="eyebrow">{t.liveQueue}</div>
          <h2 id="landing-queue-title">{t.landingQueueTitle}</h2>
          <p>{t.landingQueueText}</p>
        </div>
        <button type="button" className="btn white" onClick={props.onSignIn}>
          <Icon name="queue" size={18} /> {t.landingQueueCta}
        </button>
      </section>

      <section className="stack landing-section" aria-labelledby="landing-portals-title">
        <SectionHead id="landing-portals-title" title={t.landingPortalsTitle}
          text={t.landingPortalsText} />
        <div className="grid landing-portals">
          {portals.map((p) => (
            <article key={p.title} className="card landing-portal portal-card">
              <span className="stat-icon landing-portal-icon">
                <Icon name={p.icon} size={22} />
              </span>
              <h3>{p.title}</h3>
              <p className="muted">{p.text}</p>
            </article>
          ))}
        </div>
      </section>

      <section className="stack landing-section" aria-labelledby="landing-faq-title">
        <SectionHead id="landing-faq-title" title={t.landingFaqTitle}
          text={t.landingFaqText}>
          <a className="btn outline" href="#/faq">{t.faq}</a>
        </SectionHead>
        <div className="landing-faq">
          {faq.map((s) => (
            <details key={s.heading} className="card landing-faq-item">
              <summary><span className="landing-faq-q">{s.heading}</span></summary>
              {s.body.map((p) => <p key={p.slice(0, 40)} className="muted">{p}</p>)}
            </details>
          ))}
        </div>
      </section>

      <section className="landing-cta" aria-labelledby="landing-cta-title">
        <div className="section-head-text cta-head">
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
