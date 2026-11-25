"""Build disposable LocalEnrichmentTests artifacts from verified upstream downloads."""

import hashlib
from pathlib import Path
from shutil import copyfile
import sys
from tempfile import TemporaryDirectory
from zipfile import ZipFile

import onnx
from onnx.utils import extract_model
from onnxruntime.quantization import QuantType, quantize_dynamic
from onnxruntime.quantization.shape_inference import quant_pre_process


def verify(path: Path, sha256: str) -> None:
    """Reject a source file if it differs from the documented artifact."""
    with path.open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != sha256:
            raise ValueError(f"Unexpected SHA-256: {path}")


def quantize_rapidocr(source: bytes, work: Path, destination: Path) -> None:
    """Expose Paddle's constant weights to the ONNX Runtime quantizer without changing their values."""
    model = onnx.load_model_from_string(source)
    weights = {node.input[1] for node in model.graph.node if node.op_type in ("Conv", "MatMul")}
    for node in list(model.graph.node):
        if node.op_type == "Constant" and node.output[0] in weights:
            weight = model.graph.initializer.add()
            weight.CopyFrom(node.attribute[0].t)
            weight.name = node.output[0]
            model.graph.node.remove(node)
    prepared = work / "prepared.onnx"
    inferred = work / "inferred.onnx"
    onnx.save(model, prepared)
    quant_pre_process(str(prepared), str(inferred), skip_optimization=True, skip_symbolic_shape=True)
    quantize_dynamic(str(inferred), str(destination), op_types_to_quantize=["Conv", "MatMul"], weight_type=QuantType.QUInt8)


def prepare_models(downloads: Path, destination: Path) -> None:
    """Split the paired SigLIP export and quantize the detector and recognizer from RapidOCR's wheel."""
    rapidocr = downloads / "rapidocr_onnxruntime-1.4.4-py3-none-any.whl"
    siglip = downloads / "siglip-paired-int8.onnx"
    tokenizer = downloads / "tokenizer.json"
    verify(rapidocr, "971d7d5f223a7a808662229df1ef69893809d8457d834e6373d3854bc1782cbf")
    verify(siglip, "6f4f2d66dac783d6a72204961df627789fc559c98ab76f8ea36c4f6b1ba89058")
    verify(tokenizer, "c6e405cb7c670d56636a9402c81023a55bc6c3c53d89cf02b92f5c5005bfe920")

    destination.mkdir(parents=True, exist_ok=False)
    with TemporaryDirectory() as work, ZipFile(rapidocr) as archive:
        for part in ("det", "rec"):
            source = archive.read(f"rapidocr_onnxruntime/models/ch_PP-OCRv4_{part}_infer.onnx")
            quantize_rapidocr(source, Path(work), destination / f"rapidocr-{part}-int8.onnx")
    extract_model(str(siglip), str(destination / "siglip-vision-int8.onnx"), ["pixel_values"], ["image_embeds"])
    extract_model(str(siglip), str(destination / "siglip-text-int8.onnx"), ["input_ids"], ["text_embeds"])
    copyfile(tokenizer, destination / tokenizer.name)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("usage: prepare_models.py DOWNLOAD_DIR NEW_MODEL_DIR")
    prepare_models(Path(sys.argv[1]), Path(sys.argv[2]))
