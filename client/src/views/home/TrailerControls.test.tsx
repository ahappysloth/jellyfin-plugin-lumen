import { cleanup, fireEvent, render, screen } from '@testing-library/preact';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { useTrailerControls } from './lazyTrailer';
import { TrailerControls, MuteButton } from './TrailerControls';

describe('MuteButton', () => {
  afterEach(cleanup);

  it('names and draws what pressing it does, and says the other state', () => {
    const onChange = vi.fn();
    const { rerender } = render(<MuteButton volume={100} setVolume={vi.fn()} muted onChange={onChange} />);
    fireEvent.click(screen.getByRole('button', { name: 'Unmute trailer' }));
    expect(onChange).toHaveBeenCalledWith(false);

    rerender(<MuteButton volume={100} setVolume={vi.fn()} muted={false} onChange={onChange} />);
    fireEvent.click(screen.getByRole('button', { name: 'Mute trailer' }));
    expect(onChange).toHaveBeenLastCalledWith(true);
  });

  it('unmutes on input, remembers the level across mute and restores it after sliding to zero', () => {
    const Controls = () => <TrailerControls state={useTrailerControls()} />;
    const view = render(<Controls />);
    const slider = screen.getByRole('slider', { name: 'Trailer volume' });
    expect(slider).toHaveValue('0');
    fireEvent.input(slider, { target: { value: '38' } });
    expect(slider).toHaveAttribute('aria-valuetext', '38%');
    fireEvent.click(screen.getByRole('button', { name: 'Mute trailer' }));
    expect(slider).toHaveValue('0');
    fireEvent.click(screen.getByRole('button', { name: 'Unmute trailer' }));
    expect(slider).toHaveValue('38');
    fireEvent.input(slider, { target: { value: '0' } });
    expect(screen.getByRole('button', { name: 'Unmute trailer' })).toBeVisible();
    view.unmount();
    render(<Controls />);
    fireEvent.click(screen.getByRole('button', { name: 'Unmute trailer' }));
    expect(screen.getByRole('slider')).toHaveValue('38');
  });

  it('hands focus to the control before it (Pause) when it goes while focused, not to the page', () => {
    const Controls = ({ mute }: { mute: boolean }) => (
      <div>
        <button type="button">Pause</button>
        {mute && <MuteButton volume={100} setVolume={vi.fn()} muted onChange={vi.fn()} />}
      </div>
    );
    const { rerender } = render(<Controls mute />);
    screen.getByRole('button', { name: 'Unmute trailer' }).focus();

    rerender(<Controls mute={false} />);

    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Pause' }));
  });

  it("hands focus to Pause after it too (the banner's order on a wide screen)", () => {
    const Controls = ({ mute }: { mute: boolean }) => (
      <div>
        <div role="tablist" />
        {mute && <MuteButton volume={100} setVolume={vi.fn()} muted onChange={vi.fn()} />}
        <button type="button">Pause</button>
      </div>
    );
    const { rerender } = render(<Controls mute />);
    screen.getByRole('button', { name: 'Unmute trailer' }).focus();

    rerender(<Controls mute={false} />);

    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Pause' }));
  });

  it('leaves focus alone when it goes without it', () => {
    const Controls = ({ mute }: { mute: boolean }) => (
      <div>
        <button type="button">Pause</button>
        {mute && <MuteButton volume={100} setVolume={vi.fn()} muted onChange={vi.fn()} />}
        <button type="button">Other</button>
      </div>
    );
    const { rerender } = render(<Controls mute />);
    screen.getByRole('button', { name: 'Other' }).focus();

    rerender(<Controls mute={false} />);

    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Other' }));
  });
});
