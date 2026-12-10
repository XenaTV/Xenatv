#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod catalogo;

use eframe::egui::{self, Align, Color32, FontId, Layout, RichText, Stroke, Vec2};
use std::path::PathBuf;

struct XenaTv {
    catalogo: catalogo::Catalogo,
    pasta: String,
    busca: String,
    aba: String,
    tela_cheia: bool,
}

impl Default for XenaTv {
    fn default() -> Self {
        let catalogo = catalogo::Catalogo::default();
        Self { catalogo, pasta: "Todos os canais".into(), busca: String::new(), aba: "Início".into(), tela_cheia: true }
    }
}

impl XenaTv {
    fn abrir_lista_de_teste_local(&mut self) {
        let caminho = std::env::args().nth(1).map(PathBuf::from);
        if let Some(path) = caminho {
            if let Ok(texto) = std::fs::read_to_string(path) {
                self.catalogo = catalogo::Catalogo::from_m3u(&texto);
            }
        }
    }

    fn cor_vidro() -> Color32 { Color32::from_rgba_unmultiplied(11, 12, 24, 218) }
    fn acento() -> Color32 { Color32::from_rgb(166, 113, 255) }

    fn topo(&mut self, ui: &mut egui::Ui) {
        egui::Frame::new()
            .fill(Color32::from_rgba_unmultiplied(12, 13, 25, 205))
            .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166,113,255,65)))
            .corner_radius(18)
            .inner_margin(egui::Margin::symmetric(18, 10))
            .show(ui, |ui| {
                ui.horizontal_centered(|ui| {
                    ui.label(RichText::new("✦ XenaTV").font(FontId::proportional(22.0)).strong().color(Self::acento()));
                    ui.add_space(16.0);
                    for item in ["Buscar", "Início", "Ao Vivo", "Eventos", "Filmes e Séries", "Favoritos", "Jogos"] {
                        let selected = self.aba == item;
                        let response = ui.selectable_label(selected, RichText::new(item).size(14.0).color(if selected { Color32::WHITE } else { Color32::from_rgb(210,207,225) }));
                        if response.clicked() { self.aba = item.to_string(); }
                    }
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        if ui.button("⚙ Configurações").clicked() { self.aba = "Configurações".into(); }
                    });
                });
            });
    }

    fn painel_canais(&mut self, ui: &mut egui::Ui) {
        egui::Frame::new()
            .fill(Self::cor_vidro())
            .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166,113,255,95)))
            .corner_radius(22)
            .inner_margin(14)
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.heading(RichText::new("Canais").color(Color32::WHITE));
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        ui.label(RichText::new(format!("{} canais", self.catalogo.canais.len())).color(Color32::from_rgb(190,177,220)));
                    });
                });
                ui.add_space(6.0);
                ui.add(egui::TextEdit::singleline(&mut self.busca).hint_text("⌕ Buscar canal em todas as pastas").desired_width(f32::INFINITY));
                ui.add_space(8.0);
                ui.horizontal_wrapped(|ui| {
                    for nome in ["Todos os canais", "Recentes", "Favoritos"] {
                        if ui.selectable_label(self.pasta == nome, nome).clicked() { self.pasta = nome.into(); }
                    }
                });
                ui.separator();
                ui.label(RichText::new("PASTAS").strong().color(Self::acento()));
                let pastas = self.catalogo.pastas();
                egui::ScrollArea::horizontal().show(ui, |ui| {
                    ui.horizontal(|ui| {
                        for (nome, total) in &pastas {
                            let label = format!("▰ {} ({})", nome, total);
                            if ui.selectable_label(self.pasta == *nome, label).clicked() { self.pasta = nome.clone(); }
                        }
                    });
                });
                ui.separator();
                let encontrados = self.catalogo.filtrar(&self.pasta, &self.busca);
                if encontrados.is_empty() {
                    ui.add_space(24.0);
                    ui.vertical_centered(|ui| {
                        ui.label(RichText::new(if self.catalogo.canais.is_empty() { "Importe uma lista M3U para carregar todos os canais." } else { "Nenhum canal nesta pasta ou pesquisa." }).color(Color32::from_rgb(185,181,202)));
                    });
                } else {
                    egui::ScrollArea::vertical().auto_shrink([false,false]).show_rows(ui, 64.0, encontrados.len(), |ui, range| {
                        for idx in range {
                            let canal = &self.catalogo.canais[encontrados[idx]];
                            egui::Frame::new().fill(Color32::from_rgba_unmultiplied(255,255,255,8)).corner_radius(10).inner_margin(8).show(ui, |ui| {
                                ui.horizontal(|ui| {
                                    ui.label(RichText::new(format!("{:>3}", encontrados[idx]+1)).color(Self::acento()).monospace());
                                    ui.label(RichText::new("▣").color(Self::acento()));
                                    ui.vertical(|ui| {
                                        ui.label(RichText::new(&canal.nome).strong().color(Color32::WHITE));
                                        ui.label(RichText::new(&canal.grupo).size(11.0).color(Color32::from_rgb(174,169,190)));
                                    });
                                });
                            });
                        }
                    });
                }
                ui.add_space(4.0);
                ui.label(RichText::new("Enter assiste · S favorita · G guia · L esconde a lista").size(11.0).color(Color32::from_rgb(174,169,190)));
            });
    }
}

impl eframe::App for XenaTv {
    fn ui(&mut self, ui: &mut egui::Ui, _frame: &mut eframe::Frame) {
        let ctx = ui.ctx().clone();
        ctx.set_visuals(egui::Visuals::dark());
        if ctx.input(|i| i.key_pressed(egui::Key::F11)) {
            self.tela_cheia = !self.tela_cheia;
            ctx.send_viewport_cmd(egui::ViewportCommand::Fullscreen(self.tela_cheia));
        }

        egui::CentralPanel::default()
            .frame(egui::Frame::new().fill(Color32::from_rgb(4, 5, 10)))
            .show(ui, |ui| {
                let area = ui.max_rect();
                ui.painter().rect_filled(area, 0.0, Color32::from_rgb(4, 5, 10));

                // O vídeo real será conectado ao backend mpv nesta fundação; não mostramos conteúdo fictício.
                let topo_rect = egui::Rect::from_min_size(
                    area.min + Vec2::new(18.0, 14.0),
                    Vec2::new((area.width() - 36.0).max(100.0), 56.0),
                );
                ui.scope_builder(
                    egui::UiBuilder::new()
                        .id_salt("xenatv_top_navigation")
                        .max_rect(topo_rect)
                        .layout(Layout::top_down(Align::Min)),
                    |ui| self.topo(ui),
                );

                let painel_rect = egui::Rect::from_min_size(
                    area.min + Vec2::new(18.0, 82.0),
                    Vec2::new(440.0, (area.height() - 100.0).max(220.0)),
                );
                ui.scope_builder(
                    egui::UiBuilder::new()
                        .id_salt("xenatv_channel_overlay")
                        .max_rect(painel_rect)
                        .layout(Layout::top_down(Align::Min)),
                    |ui| self.painel_canais(ui),
                );
            });
    }
}

fn main() -> eframe::Result<()> {
    let mut app = XenaTv::default();
    app.abrir_lista_de_teste_local();
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_title("XenaTV")
            .with_inner_size([1440.0, 900.0])
            .with_min_inner_size([1024.0, 650.0])
            .with_fullscreen(true),
        ..Default::default()
    };
    eframe::run_native("XenaTV", options, Box::new(|_cc| Ok(Box::new(app))))
}
