import React from 'react';
import { createRoot } from 'react-dom/client';
import '@fontsource/cairo/400.css';
import '@fontsource/cairo/600.css';
import '@fontsource/cairo/700.css';
import '@fontsource/cairo/800.css';
import '@fontsource/inter/400.css';
import '@fontsource/inter/600.css';
import '@fontsource/inter/700.css';
import '@fontsource/inter/800.css';
import './styles.css';
import App from './App';
import QueueDisplayPage from './QueueDisplayPage';

// Round 6E: /display is a fully standalone waiting-room TV route. It never mounts the
// staff/patient shell, never loads the staff JWT, and only uses the display DTO/token.
const isDisplayRoute = window.location.pathname.replace(/\/+$/, '') === '/display';

createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    {isDisplayRoute ? <QueueDisplayPage /> : <App />}
  </React.StrictMode>,
);
