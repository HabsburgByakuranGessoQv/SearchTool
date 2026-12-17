use crate::{desktop_preferences, require, PreviewTextStyle, Result, SearchWindow, SettingsWindow};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use slint::ComponentHandle;
use std::{path::Path, sync::mpsc, thread};

const KEY: &str = "previewAppearance";
const INVALID: &str = "文字显示设置无效。";

#[derive(Clone, Copy, Debug, Eq, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Appearance {
    version: u8,
    font: i32,
    size: i32,
    rule_marks: bool,
    find_marks: bool,
}

impl Default for Appearance {
    fn default() -> Self {
        Self { version: 1, font: 0, size: 13, rule_marks: true, find_marks: true }
    }
}

impl Appearance {
    fn validate(self) -> Result<Self> {
        require(self.version == 1 && (0..=2).contains(&self.font) && (10..=36).contains(&self.size), INVALID)?;
        Ok(self)
    }

    pub(super) fn read(fields: &Map<String, Value>) -> Result<Self> {
        match fields.get(KEY) {
            None => Ok(Self::default()),
            Some(value) => serde_json::from_value::<Self>(value.clone()).map_err(|_| INVALID.into())
                .and_then(Self::validate),
        }
    }

    fn save(self, data: &Path) -> Result<()> {
        desktop_preferences::update(data, |fields| {
            Self::read(fields)?;
            let value = serde_json::to_value(self)?;
            if fields.get(KEY) == Some(&value) { return Ok(false); }
            fields.insert(KEY.into(), value);
            Ok(true)
        })
    }

    pub(super) fn apply(self, ui: &SearchWindow) {
        let family = ["Consolas", "Microsoft YaHei UI", "SimSun"][self.font as usize];
        ui.set_preview_text_style(PreviewTextStyle { family: family.into(), font_index: self.font,
            size: self.size, rule_marks: self.rule_marks, find_marks: self.find_marks });
        ui.invoke_preview_text_style_changed();
    }

    fn shown(ui: &SearchWindow) -> Self {
        let style = ui.get_preview_text_style();
        Self { version: 1, font: style.font_index, size: style.size,
            rule_marks: style.rule_marks, find_marks: style.find_marks }
    }
}

pub(super) fn wire(main: &SearchWindow, settings: &SettingsWindow, data: &Path, fields: Option<&Map<String, Value>>) {
    let loaded = fields.map(Appearance::read).transpose();
    settings.set_preview_style_load_error(loaded.as_ref().err()
        .map(|error| format!("{error} 原设置已保留。")).unwrap_or_default().into());
    loaded.ok().flatten().unwrap_or_default().apply(main);

    let window = main.as_weak();
    let editor = settings.as_weak();
    let folder = data.to_owned();
    let (writer, pending) = mpsc::channel::<(Appearance, bool)>();
    let target_window = window.clone();
    let target_editor = editor.clone();
    let _ = thread::Builder::new().name("preview-appearance-settings".into()).spawn(move || {
        for (value, from_settings) in pending {
            let saved = value.save(&folder).is_ok();
            let window = target_window.clone();
            let editor = target_editor.clone();
            let _ = slint::invoke_from_event_loop(move || {
                if from_settings {
                    if let Some(dialog) = editor.upgrade() {
                        dialog.set_preview_style_saving(false);
                        if saved { dialog.set_preview_style_load_error("".into()); }
                        dialog.set_preview_style_status(if saved { "已应用并保存。" } else { "本次已应用，设置未保存。" }.into());
                    }
                } else if !saved {
                    if let Some(ui) = window.upgrade().filter(|ui| Appearance::shown(ui) == value) {
                        ui.set_status("本次文字显示已更改，但设置未能保存。".into());
                    }
                }
            });
        }
    });
    let detached_writer = writer.clone();
    let detached_owner = window.clone();
    main.on_update_preview_marks(move |rule_marks, find_marks| {
        let Some(ui) = detached_owner.upgrade().filter(|ui| !ui.get_exit_preparing() && !ui.get_exit_pending()) else { return };
        let current = Appearance::shown(&ui);
        let value = Appearance { rule_marks, find_marks, ..current };
        if current == value { return; }
        value.apply(&ui);
        if detached_writer.send((value, false)).is_err() {
            ui.set_status("本次文字显示已更改，但设置未能保存。".into());
        }
    });
    settings.on_apply_preview_style(move |font, size, rule_marks, find_marks| {
        let (Some(ui), Some(dialog)) = (window.upgrade(), editor.upgrade()) else { return };
        if !dialog.window().is_visible() || dialog.get_preview_style_saving() ||
            ui.get_exit_preparing() || ui.get_exit_pending() { return; }
        let value = Appearance { version: 1, font, size, rule_marks, find_marks };
        if value.validate().is_err() {
            dialog.set_preview_style_status(INVALID.into());
            return;
        }
        value.apply(&ui);
        dialog.set_preview_style_saving(true);
        dialog.set_preview_style_status("".into());
        if writer.send((value, true)).is_err() {
            dialog.set_preview_style_saving(false);
            dialog.set_preview_style_status("本次已应用，设置未保存。".into());
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn frozen_wpf_style_round_trips_and_rejects_unsupported_values() {
        assert_eq!(Appearance::read(&Map::new()).unwrap(), Appearance::default());
        let source = json!({KEY:{"version":1,"font":1,"size":16,"ruleMarks":false,"findMarks":false}});
        let mut fields = source.as_object().unwrap().clone();
        assert_eq!(serde_json::to_value(Appearance::read(&fields).unwrap()).unwrap(), source[KEY]);
        for (key, replacement) in [("version",json!(2)),("font",json!(3)),("size",json!(37)),("findMarks",json!(1))] {
            fields.get_mut(KEY).unwrap()[key] = replacement;
            assert!(Appearance::read(&fields).is_err());
            fields.insert(KEY.into(), source[KEY].clone());
        }
    }
}
