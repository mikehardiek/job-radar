import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import ContactList from './ContactList';

const c = (over: Record<string, unknown> = {}) => ({
  id: 1, name: 'Dana Example', role: 'CTO', relationship: 'hiring_manager', email: 'dana@example.test',
  linkedInUrl: 'https://www.linkedin.com/in/dana-example', note: 'Met at the intro call.', ...over,
});

describe('ContactList', () => {
  it('Links_email_and_linkedin_safely', () => {
    render(<ContactList contacts={[c()]} />);
    expect(screen.getByRole('link', { name: 'dana@example.test' })).toHaveAttribute('href', 'mailto:dana@example.test');
    const li = screen.getByRole('link', { name: /LinkedIn/ });
    expect(li).toHaveAttribute('href', 'https://www.linkedin.com/in/dana-example');
    expect(li).toHaveAttribute('target', '_blank');
    expect(li).toHaveAttribute('rel', 'noopener noreferrer');
    expect(screen.getByText('Met at the intro call.')).toBeInTheDocument();
  });

  it('Does_not_link_an_unsafe_url', () => {
    render(<ContactList contacts={[c({ linkedInUrl: 'javascript:alert(1)', email: null })]} />);
    expect(screen.queryByRole('link')).toBeNull();
  });
});
