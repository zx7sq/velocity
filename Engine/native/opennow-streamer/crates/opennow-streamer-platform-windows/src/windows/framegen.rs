use ::windows::Win32::Graphics::Direct3D::Fxc::D3DCompile;
use ::windows::Win32::Graphics::Direct3D::{D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST, ID3DBlob};
use ::windows::Win32::Graphics::Direct3D11::*;
use ::windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT, DXGI_SAMPLE_DESC};
use ::windows::core::PCSTR;

pub(super) fn enabled_by_environment() -> bool {
    std::env::var("VELOCITY_FRAME_GEN").as_deref() == Ok("1")
}

#[derive(Clone, Copy)]
pub(super) struct Look {
    pub(super) extrapolation: f32,
    pub(super) sharpness: f32,
}

#[repr(C)]
struct Constants {
    texel: [f32; 2],
    extrapolation: f32,
    sharpness: f32,
}

pub(super) struct Pipeline {
    pub(super) generate: bool,
    pub(super) sharpen: bool,
    vertex: ID3D11VertexShader,
    pixel: ID3D11PixelShader,
    sampler: ID3D11SamplerState,
    constants: ID3D11Buffer,
    rasterizer: ID3D11RasterizerState,
}

impl Pipeline {
    pub(super) fn new(device: &ID3D11Device) -> Result<Self, String> {
        let vertex_code = compile(c"vertex_main", c"vs_5_0")?;
        let pixel_code = compile(c"pixel_main", c"ps_5_0")?;
        let mut vertex = None;
        let mut pixel = None;
        let mut sampler = None;
        let mut constants = None;
        let mut rasterizer = None;
        unsafe {
            device
                .CreateVertexShader(bytecode(&vertex_code), None, Some(&mut vertex))
                .map_err(|error| format!("create frame generation vertex shader: {error}"))?;
            device
                .CreatePixelShader(bytecode(&pixel_code), None, Some(&mut pixel))
                .map_err(|error| format!("create frame generation pixel shader: {error}"))?;
            device
                .CreateSamplerState(
                    &D3D11_SAMPLER_DESC {
                        Filter: D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                        AddressU: D3D11_TEXTURE_ADDRESS_CLAMP,
                        AddressV: D3D11_TEXTURE_ADDRESS_CLAMP,
                        AddressW: D3D11_TEXTURE_ADDRESS_CLAMP,
                        MaxAnisotropy: 1,
                        MaxLOD: f32::MAX,
                        ComparisonFunc: D3D11_COMPARISON_NEVER,
                        ..Default::default()
                    },
                    Some(&mut sampler),
                )
                .map_err(|error| format!("create frame generation sampler: {error}"))?;
            device
                .CreateBuffer(
                    &D3D11_BUFFER_DESC {
                        ByteWidth: std::mem::size_of::<Constants>() as u32,
                        Usage: D3D11_USAGE_DEFAULT,
                        BindFlags: D3D11_BIND_CONSTANT_BUFFER.0 as u32,
                        ..Default::default()
                    },
                    None,
                    Some(&mut constants),
                )
                .map_err(|error| format!("create frame generation constants: {error}"))?;
            device
                .CreateRasterizerState(
                    &D3D11_RASTERIZER_DESC {
                        FillMode: D3D11_FILL_SOLID,
                        CullMode: D3D11_CULL_NONE,
                        DepthClipEnable: true.into(),
                        ..Default::default()
                    },
                    Some(&mut rasterizer),
                )
                .map_err(|error| format!("create frame generation rasterizer: {error}"))?;
        }
        Ok(Self {
            generate: enabled_by_environment(),
            sharpen: std::env::var("VELOCITY_SHARPEN").as_deref() == Ok("1"),
            vertex: vertex.ok_or("no frame generation vertex shader")?,
            pixel: pixel.ok_or("no frame generation pixel shader")?,
            sampler: sampler.ok_or("no frame generation sampler")?,
            constants: constants.ok_or("no frame generation constants")?,
            rasterizer: rasterizer.ok_or("no frame generation rasterizer")?,
        })
    }

    pub(super) fn draw(
        &self,
        context: &ID3D11DeviceContext,
        target: &ID3D11RenderTargetView,
        history: &History,
        size: (u32, u32),
        look: Look,
    ) {
        let constants = Constants {
            texel: [1.0 / size.0 as f32, 1.0 / size.1 as f32],
            extrapolation: look.extrapolation,
            sharpness: if self.sharpen { look.sharpness } else { 0.0 },
        };
        unsafe {
            context.UpdateSubresource(
                &self.constants,
                0,
                None,
                std::ptr::from_ref(&constants).cast(),
                0,
                0,
            );
            context.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            context.VSSetShader(&self.vertex, None);
            context.PSSetShader(&self.pixel, None);
            context.PSSetShaderResources(
                0,
                Some(&[
                    Some(history.latest().clone()),
                    Some(history.previous().clone()),
                ]),
            );
            context.PSSetSamplers(0, Some(&[Some(self.sampler.clone())]));
            context.PSSetConstantBuffers(0, Some(&[Some(self.constants.clone())]));
            context.RSSetState(&self.rasterizer);
            context.RSSetViewports(Some(&[D3D11_VIEWPORT {
                Width: size.0 as f32,
                Height: size.1 as f32,
                MaxDepth: 1.0,
                ..Default::default()
            }]));
            context.OMSetRenderTargets(Some(&[Some(target.clone())]), None);
            context.Draw(3, 0);
            context.PSSetShaderResources(0, Some(&[None, None]));
            context.OMSetRenderTargets(None, None);
        }
    }
}

struct Slot {
    shader_view: ID3D11ShaderResourceView,
    output: ID3D11VideoProcessorOutputView,
}

impl Slot {
    fn new(
        device: &ID3D11Device,
        video_device: &ID3D11VideoDevice,
        enumerator: &ID3D11VideoProcessorEnumerator,
        format: DXGI_FORMAT,
        size: (u32, u32),
    ) -> Result<Self, String> {
        let mut texture = None;
        unsafe {
            device
                .CreateTexture2D(
                    &D3D11_TEXTURE2D_DESC {
                        Width: size.0,
                        Height: size.1,
                        MipLevels: 1,
                        ArraySize: 1,
                        Format: format,
                        SampleDesc: DXGI_SAMPLE_DESC {
                            Count: 1,
                            Quality: 0,
                        },
                        Usage: D3D11_USAGE_DEFAULT,
                        BindFlags: (D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE).0 as u32,
                        ..Default::default()
                    },
                    None,
                    Some(&mut texture),
                )
                .map_err(|error| format!("create frame generation history texture: {error}"))?;
        }
        let texture = texture.ok_or("no frame generation history texture")?;
        let mut shader_view = None;
        unsafe {
            device
                .CreateShaderResourceView(&texture, None, Some(&mut shader_view))
                .map_err(|error| format!("create frame generation history view: {error}"))?;
        }
        let mut output = None;
        unsafe {
            video_device
                .CreateVideoProcessorOutputView(
                    &texture,
                    enumerator,
                    &D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC {
                        ViewDimension: D3D11_VPOV_DIMENSION_TEXTURE2D,
                        Anonymous: D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC_0 {
                            Texture2D: D3D11_TEX2D_VPOV { MipSlice: 0 },
                        },
                    },
                    Some(&mut output),
                )
                .map_err(|error| format!("create frame generation output view: {error}"))?;
        }
        Ok(Self {
            shader_view: shader_view.ok_or("no frame generation history view")?,
            output: output.ok_or("no frame generation output view")?,
        })
    }
}

/// Two RGB frames at the swap-chain size. The newest real frame is `latest`;
/// the one before it is `previous`. Generated frames extrapolate from the pair.
pub(super) struct History {
    slots: [Slot; 2],
    latest: usize,
    stored: u32,
}

impl History {
    pub(super) fn new(
        device: &ID3D11Device,
        video_device: &ID3D11VideoDevice,
        enumerator: &ID3D11VideoProcessorEnumerator,
        format: DXGI_FORMAT,
        size: (u32, u32),
    ) -> Result<Self, String> {
        Ok(Self {
            slots: [
                Slot::new(device, video_device, enumerator, format, size)?,
                Slot::new(device, video_device, enumerator, format, size)?,
            ],
            latest: 0,
            stored: 0,
        })
    }

    pub(super) fn write_target(&self) -> &ID3D11VideoProcessorOutputView {
        &self.slots[1 - self.latest].output
    }

    pub(super) fn commit(&mut self) {
        self.latest = 1 - self.latest;
        self.stored = self.stored.saturating_add(1);
    }

    pub(super) fn has_pair(&self) -> bool {
        self.stored >= 2
    }

    fn latest(&self) -> &ID3D11ShaderResourceView {
        &self.slots[self.latest].shader_view
    }

    fn previous(&self) -> &ID3D11ShaderResourceView {
        &self.slots[1 - self.latest].shader_view
    }
}

fn bytecode(code: &ID3DBlob) -> &[u8] {
    unsafe { std::slice::from_raw_parts(code.GetBufferPointer().cast(), code.GetBufferSize()) }
}

fn compile(entry: &std::ffi::CStr, target: &std::ffi::CStr) -> Result<ID3DBlob, String> {
    let source = include_bytes!("framegen.hlsl");
    let mut code = None;
    let mut errors = None;
    let result = unsafe {
        D3DCompile(
            source.as_ptr().cast(),
            source.len(),
            PCSTR::null(),
            None,
            None,
            PCSTR(entry.as_ptr().cast()),
            PCSTR(target.as_ptr().cast()),
            0,
            0,
            &mut code,
            Some(&mut errors),
        )
    };
    if let Err(error) = result {
        let detail = errors
            .map(|errors| unsafe {
                String::from_utf8_lossy(std::slice::from_raw_parts(
                    errors.GetBufferPointer().cast(),
                    errors.GetBufferSize(),
                ))
                .into_owned()
            })
            .unwrap_or_default();
        return Err(format!(
            "compile frame generation shader: {error}: {detail}"
        ));
    }
    code.ok_or_else(|| "no frame generation shader bytecode".to_owned())
}
