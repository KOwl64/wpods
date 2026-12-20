import { createChoiceList } from '../components/choiceList';
import { Note } from '../components/common';
import { createSwitchRow } from '../components/switchRow';
import { setClass, setChecked, setText } from '../dom';
import { post } from '../host';
import { t, type LabelKey } from '../i18n';
import { Icon } from '../icons';
import type { BackgroundSound, BackgroundStatus } from '../protocol';
import { store } from '../state';
import type { Ctx, Page } from './page';

const SOUNDS: BackgroundSound[] = ['white', 'pink', 'brown', 'rain', 'ocean'];
const STATUS: Record<BackgroundStatus, LabelKey> = {
  off: 'background.enabledDesc',
  waiting: 'background.waiting',
  playing: 'background.playing',
  failed: 'background.failed',
};

export const createBackground = (ctx: Ctx): Page => {
  const enabled = createSwitchRow({
    id: 'backgroundEnabledTitle',
    title: 'background.enabled',
    desc: null,
    onChange: (value) => {
      store.background.enabled = value;
      post({ type: 'setBackgroundEnabled', value });
      ctx.update('background');
    },
  });
  const duck = createSwitchRow({
    id: 'backgroundDuckTitle',
    title: 'background.duck',
    desc: 'background.duckDesc',
    onChange: (value) => {
      store.background.duck = value;
      post({ type: 'setBackgroundDuck', value });
      ctx.update('background');
    },
  });
  const sounds = createChoiceList<BackgroundSound>({
    items: SOUNDS.map((value) => ({
      value,
      label: `background.${value}` as LabelKey,
    })),
    onPick: (sound) => {
      store.background.sound = sound;
      post({ type: 'setBackgroundSound', name: sound });
      ctx.update('background');
    },
  });

  let volume!: HTMLInputElement;
  let volumeValue!: HTMLSpanElement;
  const showVolume = (value: number): void => {
    volume.style.setProperty('--v', `${value}%`);
    setText(volumeValue, t('battery.pct', { pct: value }));
  };

  let soundGroup!: HTMLElement;
  let soundList!: HTMLDivElement;
  let optionsGroup!: HTMLElement;
  const el = (
    <div class="wp-page">
      {Note({ label: 'background.note' })}
      <section class="wp-group">
        <div class="wp-list">{enabled.row}</div>
      </section>
      <section class="wp-group" ref={soundGroup}>
        <h2
          class="wp-group__title"
          id="backgroundSoundTitle"
          l:text="background.sound"
        />
        <div
          class="wp-list"
          role="group"
          aria-labelledby="backgroundSoundTitle"
          ref={soundList}
        />
      </section>
      <section class="wp-group" ref={optionsGroup}>
        <div class="wp-list">
          <div class="wp-row wp-row--stack">
            <div class="wp-row__head">
              <div class="wp-row__text">
                <span class="wp-row__title" l:text="background.volume" />
              </div>
            </div>
            <div class="wp-slider">
              <Icon name="waves" class="wp-slider__icon" />
              <input
                class="wp-slider__input"
                type="range"
                min="0"
                max="100"
                l:aria-label="background.volume"
                ref={volume}
                oninput={() => {
                  const value = Number(volume.value);
                  store.background.volume = value;
                  showVolume(value);
                  post({ type: 'previewBackgroundVolume', value });
                }}
                onchange={() => {
                  post({
                    type: 'setBackgroundVolume',
                    value: Number(volume.value),
                  });
                }}
              />
              <span class="wp-slider__value" ref={volumeValue} />
            </div>
          </div>
          {duck.row}
        </div>
      </section>
    </div>
  ) as HTMLDivElement;
  soundList.append(...sounds.rows);

  const render = (): void => {
    const b = store.background;
    setChecked(enabled.input, b.enabled);
    setText(enabled.desc, t(STATUS[b.status]));
    for (const s of SOUNDS) {
      sounds.set(s, s === b.sound);
    }
    // Off: everything stays editable but looks inactive, since nothing plays.
    setClass(soundGroup, 'wp-mixer--off', !b.enabled);
    setClass(optionsGroup, 'wp-mixer--off', !b.enabled);
    // Not while dragging: the host echo would fight the thumb.
    if (document.activeElement !== volume) {
      volume.value = String(b.volume);
    }
    showVolume(Number(volume.value));
    setChecked(duck.input, b.duck);
  };

  return { el, sections: { background: render } };
};
