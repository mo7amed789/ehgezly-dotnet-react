/// <reference types="vite/client" />

interface ImportMetaEnv {
  /**
   * Optional Google Maps JavaScript API key for the live clinic map.
   * Browser keys are visible in the bundle by design: restrict the key by
   * HTTP referrer (your domain only) and to the Maps JavaScript API.
   * When unset, ClinicMap renders its no-key card/list/directions state.
   */
  readonly VITE_GOOGLE_MAPS_API_KEY?: string;
}

interface ImportMeta {
  readonly env: ImportMetaEnv;
}
