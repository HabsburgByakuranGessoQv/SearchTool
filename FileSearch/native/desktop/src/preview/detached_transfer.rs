use super::{Result, SearchWindow, desktop_shell, detached_text, detached_visual};
use slint::ComponentHandle;
use std::cell::Cell;

#[derive(Clone, Copy)]
pub(super) enum Source {
    Text(usize),
    Visual(usize),
}

impl Source {
    pub(super) fn report_failure(self) {
        match self {
            Self::Text(id) => detached_text::transfer_failed(id),
            Self::Visual(id) => detached_visual::transfer_failed(id),
        }
    }
}

pub(super) enum Outcome {
    Opened,
    Superseded,
    Failed,
}

thread_local! {
    static QUEUED: Cell<bool> = const { Cell::new(false) };
    static OPENING: Cell<bool> = const { Cell::new(false) };
}

pub(super) fn request() {
    if OPENING.get() || QUEUED.replace(true) { return; }
    if slint::invoke_from_event_loop(|| {
        QUEUED.set(false);
        if !OPENING.get() && !detached_visual::transfer_from_text() {
            detached_text::transfer_from_visual();
        }
    }).is_err() {
        QUEUED.set(false);
    }
}

pub(super) fn can_transfer(main: &SearchWindow) -> bool {
    main.window().is_visible() && !main.get_exit_preparing() && !main.get_exit_pending()
}

pub(super) struct Transfer(Source);

impl Transfer {
    pub(super) fn new(source: Source) -> Self {
        // The hidden replacement is the only window allowed beyond the normal limit.
        let already_opening = OPENING.replace(true);
        debug_assert!(!already_opening);
        Self(source)
    }

    pub(super) fn show(&self, main: &SearchWindow, destination: &slint::Window) -> Result<()> {
        let source = match self.0 {
            Source::Text(id) => detached_text::transfer_handle(id),
            Source::Visual(id) => detached_visual::transfer_handle(id),
        }.ok_or("原独立窗口已停止跟随。")?;
        desktop_shell::show_detached_replacement(main.window(), source, destination)
    }

    pub(super) fn finish(self, outcome: Outcome) {
        match outcome {
            Outcome::Opened => match self.0 {
                Source::Text(id) => detached_text::close_transferred(id),
                Source::Visual(id) => detached_visual::close_transferred(id),
            },
            Outcome::Superseded => {},
            Outcome::Failed => self.0.report_failure(),
        }
        drop(self);
        if !matches!(outcome, Outcome::Failed) { request(); }
    }
}

impl Drop for Transfer {
    fn drop(&mut self) { OPENING.set(false); }
}
