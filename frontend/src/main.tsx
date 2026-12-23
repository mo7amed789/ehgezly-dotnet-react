import React, { Suspense, lazy } from 'react';
import { createRoot } from 'react-dom/client';
import '@fontsource/cairo/400.css';
import '@fontsource/cairo/700.css';
import '@fontsource/cairo/800.css';
import '@fontsource/inter/400.css';
import '@fontsource/inter/700.css';
import '@fontsource/inter/800.css';
import './styles.css';
import App from './App';

// Round 6E: /display is a fully standalone waiting-room TV route. It never mounts the
// staff/patient shell and only uses the display DTO/cookie. Lazy-loaded (M6) so the
// TV bundle excludes the portal code and vice versa.
const QueueDisplayPage = lazy(() => import('./QueueDisplayPage'));
const isDisplayRoute = window.location.pathname.replace(/\/+$/, '') === '/display';

createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    {isDisplayRoute
      ? <Suspense fallback={null}><QueueDisplayPage /></Suspense>
      : <App />}
  </React.StrictMode>,
);
