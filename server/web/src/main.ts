import { createApp } from 'vue';
import App from './App.vue';
import '@fontsource-variable/inter';
import './styles/tokens.css';
import './styles/base.css';
import { boot } from './stores/store';
import { initDensity, initTheme } from './stores/theme';

initTheme();
initDensity();
boot();

createApp(App).mount('#app');
