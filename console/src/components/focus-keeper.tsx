import { useEffect, useRef } from "react";

/**
 * Where the person was: the control that had focus (or, in Safari, which does not focus a clicked button, was clicked),
 * and what surrounds it, so a place near it can be found once it is gone.
 */
export type FocusSpot = {
  element: HTMLElement;
  around: readonly Element[];
  path: string;
};

const controls =
  'a[href], button, input, select, textarea, summary, [role="menuitem"], [role="tab"], [tabindex]';

let last: FocusSpot | null = null;

function spotOf(element: HTMLElement): FocusSpot {
  // A menu closes before the dialog it opened does; its trigger is what stays.
  const menu = element
    .closest('[role="menu"]')
    ?.getAttribute("aria-labelledby");
  const stays = (menu && document.getElementById(menu)) || element;
  const around: Element[] = [];
  for (let at = stays.parentElement; at; at = at.parentElement) {
    around.push(at);
  }
  return { element: stays, around, path: window.location.pathname };
}

const nothingFocused = () =>
  document.activeElement === null || document.activeElement === document.body;

/** Where focus is now, or the control that was just clicked. */
export function currentSpot(): FocusSpot | null {
  const active = document.activeElement;
  return active instanceof HTMLElement && active !== document.body
    ? spotOf(active)
    : last;
}

/** The heading of the closest section or dialog that is still on the page, else the page's `h1`. */
function headingNear(spot: FocusSpot): HTMLElement | null {
  for (const place of spot.around) {
    if (!place.isConnected || !place.matches('section, [role="dialog"]')) {
      continue;
    }
    const heading = place.querySelector<HTMLElement>("h1, h2, h3");
    if (heading) {
      return heading;
    }
  }
  return (
    document.querySelector<HTMLElement>("main h1") ??
    document.querySelector<HTMLElement>("main")
  );
}

/** Gives focus back to the spot's control, or, when that is gone or off, to the heading nearest to where it was. */
export function returnFocus(spot: FocusSpot) {
  const { element } = spot;
  if (element.isConnected && !element.matches(":disabled")) {
    element.focus();
    if (document.activeElement === element) {
      return;
    }
  }
  const heading = headingNear(spot);
  if (heading) {
    if (!heading.hasAttribute("tabindex")) {
      heading.tabIndex = -1;
      heading.style.outline = "none";
    }
    heading.focus({ preventScroll: true });
  }
}

/**
 * Keeps keyboard focus on the page (spec 0098, *Focus rules*). When the control that has focus leaves the page, focus
 * goes to the heading nearest to where it was; when it was only off for a moment (a Save that is sending), it gets
 * focus back. Code that knows a better place still puts focus there itself: this acts after it, and only when nothing
 * has focus. A move to another page is `PageEffects`' own.
 */
export function FocusKeeper() {
  useEffect(() => {
    let timer: number | undefined;
    const check = () => {
      if (!last || !nothingFocused() || !document.hasFocus()) {
        return;
      }
      if (last.path !== window.location.pathname) {
        last = null;
      } else if (!last.element.isConnected) {
        returnFocus(last);
      } else if (!last.element.matches(":disabled")) {
        last.element.focus({ preventScroll: true });
      }
    };
    // After the timers of this commit: Radix gives focus back from a closed dialog in one.
    const later = () => {
      if (last && nothingFocused()) {
        window.clearTimeout(timer);
        timer = window.setTimeout(check, 0);
      }
    };
    const onFocusIn = (event: FocusEvent) => {
      if (event.target instanceof HTMLElement) {
        last = spotOf(event.target);
      }
    };
    const onPointerDown = (event: PointerEvent) => {
      const control =
        event.target instanceof Element
          ? event.target.closest<HTMLElement>(controls)
          : null;
      // A click on nothing takes focus away on purpose.
      last = control && spotOf(control);
    };
    // Safari gives a clicked button no focus (it goes to the page, or to a focusable part around the button), so code
    // that asks what has focus would miss it. Every browser acts the same from here on.
    const onClick = (event: MouseEvent) => {
      const control =
        event.isTrusted && event.target instanceof Element
          ? event.target.closest<HTMLElement>(controls)
          : null;
      if (
        control &&
        control !== document.activeElement &&
        (nothingFocused() || document.activeElement?.contains(control))
      ) {
        control.focus({ preventScroll: true });
      }
    };
    const observer = new MutationObserver(later);
    observer.observe(document.body, {
      childList: true,
      subtree: true,
      attributes: true,
      attributeFilter: ["disabled"],
    });
    document.addEventListener("focusin", onFocusIn);
    document.addEventListener("pointerdown", onPointerDown, true);
    document.addEventListener("click", onClick, true);
    return () => {
      window.clearTimeout(timer);
      observer.disconnect();
      document.removeEventListener("focusin", onFocusIn);
      document.removeEventListener("pointerdown", onPointerDown, true);
      document.removeEventListener("click", onClick, true);
    };
  }, []);
  return null;
}

type AutoFocusHandlers = {
  onOpenAutoFocus?: (event: Event) => void;
  onCloseAutoFocus?: (event: Event) => void;
};

/**
 * A dialog's or sheet's focus handlers with a default way back: to the control that opened it, however it opened (a
 * trigger, state, a menu item), or near it when that is gone. A caller that calls `preventDefault` places focus itself.
 */
export function useFocusReturn({
  onOpenAutoFocus,
  onCloseAutoFocus,
}: AutoFocusHandlers): Required<AutoFocusHandlers> {
  const spot = useRef<FocusSpot | null>(null);
  return {
    onOpenAutoFocus: (event) => {
      spot.current = currentSpot();
      onOpenAutoFocus?.(event);
    },
    onCloseAutoFocus: (event) => {
      onCloseAutoFocus?.(event);
      if (event.defaultPrevented) {
        return;
      }
      event.preventDefault();
      // Whoever closed it may have put focus somewhere on purpose, such as on the line that says what happened. A
      // dialog around this one takes focus itself, which is not that.
      const placed =
        !nothingFocused() &&
        !document.activeElement?.matches(
          '[role="dialog"], [role="alertdialog"]',
        );
      if (!placed && spot.current) {
        returnFocus(spot.current);
      }
    },
  };
}
