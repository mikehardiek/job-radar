import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { RouterProvider } from 'react-router';
import { ApolloProvider } from '@apollo/client/react';
import { createClient, setUnauthorizedHandler } from './apollo';
import { createAppRouter } from './routes';
import './styles/base.css';
import './styles/pages.css';

const client = createClient();
const router = createAppRouter();
setUnauthorizedHandler((loginPath) => {
  void client.clearStore().catch(() => undefined);
  void router.navigate(loginPath, { replace: true });
});

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <ApolloProvider client={client}>
      <RouterProvider router={router} />
    </ApolloProvider>
  </StrictMode>,
);
