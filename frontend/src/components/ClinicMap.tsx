import { useEffect, useId, useMemo, useRef, useState } from 'react';
import type { Dict, Lang } from '../i18n';
import {
  clinicsWithCoordinates, formatDistanceMeters, googleMapsDirectionsUrl,
  haversineDistanceMeters, isValidCoordinates, visibleClinics,
  type ClinicMapPlace, type ClinicWithCoordinates, type LatLng,
} from '../clinicGeo';
import type { ClinicPhoto } from '../api';
import { ClinicPhotoGallery } from './ClinicPhotos';
import { Icon } from './ui';

/**
 * Native Ehgezly clinic map/location section (no extra dependencies).
 *
 * Behaviour, adapted from the ClinicMap library's logic:
 * - Default view is the primary clinic only; "Show all" reveals every
 *   clinic with coordinates, "This clinic only" returns.
 * - "My location" asks for geolocation only when pressed. The patient
 *   position stays in component state: it is never sent to a server or
 *   stored, and distances are haversine straight-line estimates computed
 *   in the browser.
 * - Without VITE_GOOGLE_MAPS_API_KEY (or if the live map fails to load)
 *   it renders a clean card + list + distance + external Google Maps
 *   directions state and explains the live map needs a key. No fake map.
 * - With a key, Google Maps JS is loaded dynamically and pins are drawn
 *   for the visible clinics (primary only / all) plus the patient marker
 *   when they agreed to share their location.
 */

type GeoStatus =
  | 'idle' | 'locating' | 'ready' | 'denied' | 'unsupported' | 'timeout' | 'unavailable';

/* ---- Minimal Google Maps JS typings (avoids a @types dependency) ---- */
interface GoogleLatLngBounds {
  extend(point: LatLng): void;
}
interface GoogleMapInstance {
  setCenter(point: LatLng): void;
  setZoom(zoom: number): void;
  fitBounds(bounds: GoogleLatLngBounds, padding?: number): void;
}
interface GoogleMarkerInstance {
  setMap(map: GoogleMapInstance | null): void;
  addListener(event: string, handler: () => void): void;
}
interface GoogleInfoWindowInstance {
  setContent(content: HTMLElement): void;
  open(options: { map: GoogleMapInstance; anchor: GoogleMarkerInstance }): void;
  close(): void;
}
interface GoogleMapsNamespace {
  Map: new (el: HTMLElement, options: Record<string, unknown>) => GoogleMapInstance;
  Marker: new (options: Record<string, unknown>) => GoogleMarkerInstance;
  InfoWindow: new () => GoogleInfoWindowInstance;
  LatLngBounds: new () => GoogleLatLngBounds;
  SymbolPath: { CIRCLE: number };
}

type GoogleWindow = Window & {
  google?: { maps?: GoogleMapsNamespace };
  gm_authFailure?: () => void;
};

const authFailureListeners = new Set<() => void>();
let mapsPromise: Promise<GoogleMapsNamespace> | null = null;

function loadGoogleMaps(apiKey: string, lang: Lang): Promise<GoogleMapsNamespace> {
  const w = window as GoogleWindow;
  if (w.google?.maps) return Promise.resolve(w.google.maps);
  if (mapsPromise) return mapsPromise;
  mapsPromise = new Promise<GoogleMapsNamespace>((resolve, reject) => {
    // Google calls this when the key is invalid / referrer-blocked; let
    // mounted maps fall back to the clean no-key state instead of showing
    // Google's error overlay.
    w.gm_authFailure = () => {
      mapsPromise = null;
      authFailureListeners.forEach((listener) => listener());
      reject(new Error('google_maps_auth_failure'));
    };
    const script = document.createElement('script');
    const params = new URLSearchParams({
      key: apiKey,
      language: lang === 'ar' ? 'ar' : 'en',
      region: 'EG',
      v: 'weekly',
    });
    script.src = `https://maps.googleapis.com/maps/api/js?${params.toString()}`;
    script.async = true;
    const timer = window.setTimeout(() => {
      mapsPromise = null;
      reject(new Error('google_maps_load_timeout'));
    }, 15000);
    script.onload = () => {
      window.clearTimeout(timer);
      const maps = (window as GoogleWindow).google?.maps;
      if (maps) resolve(maps);
      else {
        mapsPromise = null;
        reject(new Error('google_maps_unavailable'));
      }
    };
    script.onerror = () => {
      window.clearTimeout(timer);
      mapsPromise = null;
      reject(new Error('google_maps_load_failed'));
    };
    document.head.appendChild(script);
  });
  return mapsPromise;
}

export function ClinicMap({ t, lang, clinics, primaryClinicId, title, photos, photosClinicName }: {
  t: Dict;
  lang: Lang;
  clinics: ClinicMapPlace[];
  /** Clinic shown alone by default; omit to default to the first with coordinates. */
  primaryClinicId?: number | null;
  title?: string;
  /**
   * Real location photos of the primary clinic. When provided (even
   * empty) the gallery renders inside this section with its clean
   * "no location photos yet" state; omit to hide the gallery.
   */
  photos?: ClinicPhoto[] | null;
  photosClinicName?: string;
}) {
  const headingId = useId();
  const [showAll, setShowAll] = useState(false);
  const [patient, setPatient] = useState<LatLng | null>(null);
  const [geoStatus, setGeoStatus] = useState<GeoStatus>('idle');
  const [mapFailed, setMapFailed] = useState(false);

  const apiKey = (import.meta.env.VITE_GOOGLE_MAPS_API_KEY ?? '').trim();
  const withCoords = useMemo(() => clinicsWithCoordinates(clinics), [clinics]);
  const visible = useMemo(
    () => visibleClinics(clinics, primaryClinicId, showAll),
    [clinics, primaryClinicId, showAll],
  );
  // List order: nearest first once the patient shared their location.
  const listed = useMemo(() => {
    if (!patient) return visible;
    return [...visible].sort((a, b) =>
      haversineDistanceMeters(patient, { lat: a.latitude, lng: a.longitude }) -
      haversineDistanceMeters(patient, { lat: b.latitude, lng: b.longitude }));
  }, [visible, patient]);

  const primaryHasCoords = primaryClinicId == null
    || withCoords.some((c) => c.id === primaryClinicId);
  const canToggleAll = withCoords.length > 1
    || (!primaryHasCoords && withCoords.length > 0);
  const showLiveMap = Boolean(apiKey) && !mapFailed && visible.length > 0;

  const mapElRef = useRef<HTMLDivElement | null>(null);
  const googleMapRef = useRef<GoogleMapInstance | null>(null);
  const googleMapElRef = useRef<HTMLDivElement | null>(null);
  const markersRef = useRef<GoogleMarkerInstance[]>([]);
  const infoWindowRef = useRef<GoogleInfoWindowInstance | null>(null);

  // Auth failure (bad/restricted key) after load: fall back cleanly.
  useEffect(() => {
    if (!apiKey) return;
    const listener = () => setMapFailed(true);
    authFailureListeners.add(listener);
    return () => { authFailureListeners.delete(listener); };
  }, [apiKey]);

  // Clear pins when the section unmounts.
  useEffect(() => () => {
    markersRef.current.forEach((m) => m.setMap(null));
    markersRef.current = [];
    infoWindowRef.current?.close();
  }, []);

  const visibleKey = visible.map((c) => `${c.id}:${c.latitude},${c.longitude}`).join('|');
  const patientKey = patient ? `${patient.lat},${patient.lng}` : '';

  useEffect(() => {
    if (!showLiveMap) return;
    let cancelled = false;
    loadGoogleMaps(apiKey, lang)
      .then((maps) => {
        if (cancelled || !mapElRef.current) return;
        const first = visible[0];
        // Recreate when the canvas element was remounted (e.g. the section
        // briefly showed the no-location state between search results);
        // a Google Map stays bound to its original DOM node.
        if (!googleMapRef.current || googleMapElRef.current !== mapElRef.current) {
          googleMapElRef.current = mapElRef.current;
          googleMapRef.current = new maps.Map(mapElRef.current, {
            center: { lat: first.latitude, lng: first.longitude },
            zoom: 15,
            mapTypeControl: false,
            streetViewControl: false,
            fullscreenControl: true,
          });
        }
        const map = googleMapRef.current;
        markersRef.current.forEach((m) => m.setMap(null));
        markersRef.current = [];
        infoWindowRef.current ??= new maps.InfoWindow();
        const info = infoWindowRef.current;
        const bounds = new maps.LatLngBounds();

        for (const clinic of visible) {
          const position = { lat: clinic.latitude, lng: clinic.longitude };
          bounds.extend(position);
          const marker = new maps.Marker({
            map,
            position,
            title: clinic.name,
          });
          marker.addListener('click', () => {
            // Build DOM with textContent: clinic names are user input and
            // must never be interpolated into InfoWindow HTML.
            const box = document.createElement('div');
            const name = document.createElement('strong');
            name.textContent = clinic.name;
            const address = document.createElement('div');
            address.textContent = clinic.address;
            box.append(name, address);
            info.setContent(box);
            info.open({ map, anchor: marker });
          });
          markersRef.current.push(marker);
        }

        if (patient) {
          bounds.extend(patient);
          const marker = new maps.Marker({
            map,
            position: patient,
            title: t.clinicMapYourLocation,
            icon: {
              path: maps.SymbolPath.CIRCLE,
              scale: 9,
              fillColor: '#4c3f7d',
              fillOpacity: 1,
              strokeColor: '#ffffff',
              strokeWeight: 3,
            },
          });
          markersRef.current.push(marker);
        }

        if (visible.length + (patient ? 1 : 0) > 1) {
          map.fitBounds(bounds, 48);
        } else {
          map.setCenter({ lat: first.latitude, lng: first.longitude });
          map.setZoom(15);
        }
      })
      .catch(() => {
        if (!cancelled) setMapFailed(true);
      });
    return () => { cancelled = true; };
    // visible/patient identity is captured via visibleKey/patientKey so the
    // map is redrawn exactly when the pin set changes.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [showLiveMap, apiKey, lang, visibleKey, patientKey]);

  function requestMyLocation() {
    if (!('geolocation' in navigator) || !navigator.geolocation) {
      setGeoStatus('unsupported');
      return;
    }
    setGeoStatus('locating');
    navigator.geolocation.getCurrentPosition(
      (position) => {
        const { latitude, longitude } = position.coords;
        if (!isValidCoordinates(latitude, longitude)) {
          setGeoStatus('unavailable');
          return;
        }
        // Kept in memory only — never sent to a server, never stored.
        setPatient({ lat: latitude, lng: longitude });
        setGeoStatus('ready');
      },
      (error) => {
        if (error.code === error.PERMISSION_DENIED) setGeoStatus('denied');
        else if (error.code === error.TIMEOUT) setGeoStatus('timeout');
        else setGeoStatus('unavailable');
      },
      { enableHighAccuracy: false, timeout: 10000, maximumAge: 60000 },
    );
  }

  const geoMessage: Partial<Record<GeoStatus, string>> = {
    locating: t.clinicMapLocating,
    ready: t.clinicMapLocationReady,
    denied: t.clinicMapLocationDenied,
    unsupported: t.clinicMapLocationUnsupported,
    timeout: t.clinicMapLocationTimeout,
    unavailable: t.clinicMapLocationUnavailable,
  };

  return (
    <section className="card clinic-map" aria-labelledby={headingId}>
      <div className="between clinic-map-head">
        <h2 id={headingId}><Icon name="pin" size={20} /> {title ?? t.clinicMapTitle}</h2>
        {withCoords.length > 0 && (
          <div className="row clinic-map-actions">
            {canToggleAll && (
              <button type="button" className="btn outline clinic-map-btn"
                aria-pressed={showAll} onClick={() => setShowAll(!showAll)}>
                {showAll ? t.clinicMapOnlyThis : t.clinicMapShowAll}
              </button>
            )}
            <button type="button" className="btn light clinic-map-btn"
              aria-busy={geoStatus === 'locating'}
              disabled={geoStatus === 'locating'}
              onClick={requestMyLocation}>
              <Icon name="pin" size={17} /> {t.clinicMapMyLocation}
            </button>
          </div>
        )}
      </div>

      {withCoords.length > 0 && (
        <p className="muted clinic-map-privacy">{t.clinicMapPrivacyNote}</p>
      )}
      {geoMessage[geoStatus] && (
        <p className={geoStatus === 'ready' || geoStatus === 'locating'
          ? 'muted clinic-map-status' : 'field-error clinic-map-status'}
          role="status" aria-live="polite">
          {geoMessage[geoStatus]}
        </p>
      )}

      {visible.length === 0 ? (
        <div className="clinic-map-fallback">
          <span className="clinic-map-fallback-icon"><Icon name="pin" size={34} /></span>
          <p>{primaryClinicId != null
            ? t.clinicMapLocationNotAvailableYet
            : t.clinicMapNoClinicsWithLocation}</p>
        </div>
      ) : showLiveMap ? (
        <div ref={mapElRef} className="clinic-map-canvas"
          role="application" aria-label={title ?? t.clinicMapTitle} />
      ) : (
        <div className="clinic-map-fallback">
          <span className="clinic-map-fallback-icon"><Icon name="pin" size={34} /></span>
          <p>{mapFailed ? t.clinicMapLoadFailed : t.clinicMapLiveNeedsKey}</p>
        </div>
      )}

      {listed.length > 0 && (
        <ul className="clinic-map-list">
          {listed.map((clinic) => (
            <ClinicMapListItem key={clinic.id} t={t} clinic={clinic} patient={patient} />
          ))}
        </ul>
      )}

      {photos !== undefined && (
        <ClinicPhotoGallery t={t} lang={lang} photos={photos}
          clinicName={photosClinicName ?? ''} />
      )}
    </section>
  );
}

function ClinicMapListItem({ t, clinic, patient }: {
  t: Dict;
  clinic: ClinicWithCoordinates;
  patient: LatLng | null;
}) {
  const distance = patient
    ? formatDistanceMeters(
      haversineDistanceMeters(patient, { lat: clinic.latitude, lng: clinic.longitude }),
      { meters: t.clinicMapMetersUnit, kilometers: t.clinicMapKilometersUnit },
    )
    : null;
  return (
    <li className="clinic-map-item">
      <div className="clinic-map-item-main">
        <strong>{clinic.name}</strong>
        <span className="muted">{clinic.address}</span>
        {clinic.phone && (
          <span className="muted align-start" dir="ltr">{clinic.phone}</span>
        )}
        <span className="muted clinic-map-coords" dir="ltr">
          {clinic.latitude.toFixed(5)}, {clinic.longitude.toFixed(5)}
        </span>
        {distance && (
          <span className="clinic-map-distance">
            {t.clinicMapDistanceEstimate.replace('{distance}', distance)}
          </span>
        )}
      </div>
      <a className="btn outline clinic-map-btn"
        href={googleMapsDirectionsUrl(clinic.latitude, clinic.longitude)}
        target="_blank" rel="noopener noreferrer">
        <Icon name="pin" size={16} /> {t.clinicMapDirections}
      </a>
    </li>
  );
}
