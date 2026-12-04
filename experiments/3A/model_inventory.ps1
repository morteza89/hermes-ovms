$ErrorActionPreference = 'Stop'
$repo = 'OpenVINO/Qwen3-8B-int4-ov'
$revision = '5c47abf4b8e12ebe8e99745bb0c1ec17e0c0abcc'
$source = "https://huggingface.co/api/models/$repo/revision/${revision}?blobs=true"
$metadata = Invoke-RestMethod $source -TimeoutSec 30
if ($metadata.id -cne $repo -or $metadata.sha -cne $revision -or $metadata.cardData.license -ne 'apache-2.0') { throw 'Unexpected publisher metadata' }
$expected = @('.gitattributes','README.md','added_tokens.json','chat_template.jinja','config.json','generation_config.json','merges.txt','openvino_config.json','openvino_detokenizer.bin','openvino_detokenizer.xml','openvino_model.bin','openvino_model.xml','openvino_tokenizer.bin','openvino_tokenizer.xml','special_tokens_map.json','tokenizer.json','tokenizer_config.json','vocab.json')
if (Compare-Object $expected @($metadata.siblings.rfilename) -CaseSensitive) { throw 'Unexpected snapshot inventory' }
$files = foreach ($entry in $metadata.siblings) {
    if ($entry.lfs) {
        $algorithm = 'sha256'; $digest = $entry.lfs.sha256
        if ($digest -cnotmatch '^[0-9a-f]{64}$' -or $entry.size -ne $entry.lfs.size) { throw 'Invalid LFS metadata' }
    } else {
        $algorithm = 'git-blob-sha1'; $digest = $entry.blobId
        if ($digest -cnotmatch '^[0-9a-f]{40}$') { throw 'Invalid Git metadata' }
    }
    [ordered]@{name=$entry.rfilename; bytes=$entry.size; algorithm=$algorithm; digest=$digest}
}
[ordered]@{repository=$repo; revision=$revision; source=$source; license=$metadata.cardData.license; files=@($files)} | ConvertTo-Json -Depth 4